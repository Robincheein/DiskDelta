using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text;
using System.Xml;
using System.Xml.Serialization;

namespace DiskDelta
{
    public sealed class MigrationRecord
    {
        public string Id { get; set; }
        public string Source { get; set; }
        public string Target { get; set; }
        public bool Installed { get; set; }
        [XmlIgnore] public string Backup { get { return Source + ".DiskDelta-" + Id + ".backup"; } }
        [XmlIgnore] public string PendingLink { get { return Source + ".DiskDelta-" + Id + ".link"; } }
        [XmlIgnore] public string Staging { get { return Target + ".DiskDelta-" + Id + ".staging"; } }
        [XmlIgnore] public string Recreated { get { return Source + ".DiskDelta-" + Id + ".recreated"; } }
        [XmlIgnore] public string Archive { get { return Target + ".DiskDelta-" + Id + ".backup"; } }
        public override string ToString() { return Path.GetFileName(Source) + "   →   " + Target; }

        internal string ReadStatus(out bool canRestore, out bool canRelease)
        {
            canRestore = canRelease = false;
            try
            {
                bool backup = IsOrdinaryDirectory(Backup);
                bool linked = PrivateFiles.PointsTo(Source, Target);
                bool sourceExists = linked || PrivateFiles.Exists(Source);
                canRestore = backup && (linked || !sourceExists);
                if (linked)
                {
                    if (!IsOrdinaryDirectory(Target)) return "联接存在，目标不可用";
                    canRelease = backup;
                    return backup ? "联接有效，仍有 C 盘备份" : "联接有效，无 C 盘备份";
                }
                if (!sourceExists) return backup ? "源目录缺失，可恢复备份" : "源目录缺失";
                return IsOrdinaryDirectory(Source) ? "源目录未联接" : "源路径与记录不一致";
            }
            catch (IOException) { return "路径状态暂不可读"; }
            catch (UnauthorizedAccessException) { return "路径状态暂不可读"; }
        }

        internal static bool IsOrdinaryDirectory(string path)
        {
            return PrivateFiles.Exists(path) &&
                (File.GetAttributes(PrivateFiles.Extended(path)) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
                FileAttributes.Directory;
        }
    }

    internal sealed class FolderMigration
    {
        // The same line protocol carries progress through the elevated migration pipe.
        internal const string VerificationProgressPrefix = "\u001eDiskDeltaVerify ";
        internal const string CopyProgressPrefix = "\u001eDiskDeltaCopy ";
        internal const string PhaseProgressPrefix = "\u001eDiskDeltaPhase ";
        internal const string ReleaseProgressPrefix = "\u001eDiskDeltaRelease ";
        private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(MigrationRecord));
        private static readonly HashSet<string> Protected = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft", "Packages", "Programs", "Temp", "CrashDumps", "DiskDelta",
            "ConnectedDevicesPlatform", "Comms", ".ssh", ".gnupg", ".aws", ".azure", ".kube", ".docker", ".git",
            ".codex", ".config", ".cache", ".local"
        };

        private readonly string profile;
        private readonly string journal;
        private readonly bool installed;
        public FolderMigration(string userProfile, string dataDirectory, bool installed = false)
        {
            profile = PrivateFiles.FullPath(userProfile);
            this.installed = installed;
            journal = installed ? InstalledMigration.Journal : Path.Combine(dataDirectory, "Migrations");
        }

        public static string ResolveTarget(string source, string destination)
        {
            string name = Path.GetFileName(PrivateFiles.FullPath(source));
            destination = PrivateFiles.FullPath(destination);
            return string.Equals(Path.GetFileName(destination), name, StringComparison.OrdinalIgnoreCase)
                ? destination : Path.Combine(destination, name);
        }

        public MigrationRecord Preview(string source, string destination)
        {
            source = ValidateSource(source);
            PrivateFiles.VerifyDirectory(source);
            string target = PrivateFiles.FullPath(destination);
            if (target.Length == 3) throw new IOException("请填写目标盘内的文件夹路径。");
            var record = new MigrationRecord { Id = Guid.NewGuid().ToString("N"), Source = source, Target = target, Installed = installed };
            ValidateRecord(record);
            CheckDestination(record, false, null);
            return record;
        }

        private static void CheckDestination(MigrationRecord item, bool createParents, Action<string> log)
        {
            string root = Path.GetPathRoot(item.Target);
            RequireNtfs(root);
            if (root == Program.DefaultRoot || Volume.ReadId(root) == Volume.ReadId(Program.DefaultRoot))
                throw new IOException("请选择 C 盘以外的固定 NTFS 磁盘。");
            string parent = Path.GetDirectoryName(item.Target);
            string current = root;
            PrivateFiles.VerifyDirectory(current);
            foreach (string name in parent.Substring(root.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, name);
                if (!PrivateFiles.Exists(current))
                {
                    if (item.Installed) throw new IOException("受保护的目标目录不可用：" + current);
                    if (!createParents) return;
                    WriteLog(log, "Windows API 创建目录 " + current);
                    PrivateFiles.CreateDirectory(current);
                }
                PrivateFiles.VerifyDirectory(current);
            }
            if (PrivateFiles.Exists(item.Target))
            {
                if (item.Installed || (File.GetAttributes(PrivateFiles.Extended(item.Target)) & FileAttributes.Directory) == 0)
                    throw new IOException("目标位置已被占用，请选择其他位置。" + Environment.NewLine + item.Target);
                PrivateFiles.VerifyDirectory(item.Target);
                if (Entries(item.Target).Any())
                    throw new IOException("目标目录已有内容，请选择其他位置。" + Environment.NewLine + item.Target);
            }
        }

        public List<MigrationRecord> Load()
        {
            var result = new List<MigrationRecord>();
            if (!Directory.Exists(journal)) return result;
            foreach (string path in Directory.EnumerateFiles(journal, "*.xml").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                try
                {
                    using (var input = XmlReader.Create(path))
                    {
                        var item = (MigrationRecord)Serializer.Deserialize(input);
                        ValidateRecord(item);
                        if (Path.GetFileNameWithoutExtension(path) == item.Id) result.Add(item);
                    }
                }
                catch (InvalidOperationException) { }
                catch (IOException) { }
                catch (ArgumentException) { }
            }
            return result;
        }

        public void Move(MigrationRecord item, Action<string> log = null)
        {
            ValidateRecord(item);
            RequireNtfs(item.Target);
            using (Lock())
            {
                ReportPhase(log, "检查源目录");
                WriteLog(log, "检查源目录 " + item.Source);
                var tree = ReadTree(item.Source);
                if (installed && tree.Any(entry => !entry.Value && entry.Key.EndsWith(".sys", StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("安装目录包含驱动文件，已停止迁移。");
                if (installed && tree.Where(entry => !entry.Value).Sum(entry => new FileInfo(PrivateFiles.Extended(Path.Combine(item.Source, entry.Key))).Length) >
                    new DriveInfo(Path.GetPathRoot(item.Target)).AvailableFreeSpace)
                    throw new IOException("目标盘空间不足。");
                CheckDestination(item, true, log);
                WriteLog(log, "写入迁移记录，创建临时目录 " + item.Staging);
                Save(item);
                CreateCopyDirectory(item.Source, item.Staging);
                Copy(item.Source, item.Staging, log);

                PrivateFiles.VerifyDirectory(item.Source);
                PrivateFiles.VerifyDirectory(item.Staging);
                if (installed) InstalledMigration.RequireStopped(item.Source, item.Target);
                string emptyTarget = item.Staging + ".empty";
                bool reservedEmpty = false, sourceMoved = false, targetPromoted = false, preservedNewSource = false;
                try
                {
                    ReportPhase(log, "备份并校验副本");
                    WriteLog(log, "备份源目录 " + item.Backup);
                    MoveSource(item.Source, item.Backup, tree);
                    sourceMoved = true;
                    VerifyCopy(item.Backup, item.Staging, false, log);
                    ReportPhase(log, "建立联接");
                    CheckDestination(item, false, log);
                    if (PrivateFiles.Exists(item.Target))
                    {
                        WriteLog(log, "复用空目标目录 " + item.Target);
                        PrivateFiles.MoveDirectory(item.Target, emptyTarget);
                        reservedEmpty = true;
                        PrivateFiles.VerifyDirectory(emptyTarget);
                        if (Entries(emptyTarget).Any())
                            throw new IOException("目标目录已有新文件，请选择其他位置。");
                    }
                    WriteLog(log, "写入最终目标 " + item.Target);
                    PrivateFiles.MoveDirectory(item.Staging, item.Target);
                    targetPromoted = true;
                    WriteLog(log, "Windows API 建立目录联接 " + item.Source + " → " + item.Target);
                    PrivateFiles.CreateDirectory(item.PendingLink);
                    PrivateFiles.CreateJunction(item.PendingLink, item.Target);
                    if (!installed && PrivateFiles.Exists(item.Source))
                    {
                        PrivateFiles.VerifyDirectory(item.Source);
                        PrivateFiles.MoveDirectory(item.Source, item.Recreated);
                        preservedNewSource = true;
                        WriteLog(log, "后台程序重建了原目录，已另行保留：" + item.Recreated);
                    }
                    PrivateFiles.MoveDirectory(item.PendingLink, item.Source);
                    if (!PrivateFiles.PointsTo(item.Source, item.Target))
                        throw new IOException("无法确认目录联接。请检查迁移记录里的两份目录。");
                }
                catch (Exception ex)
                {
                    WriteLog(log, "迁移未完成，正在尝试恢复原目录");
                    try
                    {
                        if (sourceMoved && PrivateFiles.PointsTo(item.Source, item.Target))
                            Directory.Delete(PrivateFiles.Extended(item.Source), false);
                        if (sourceMoved && !PrivateFiles.Exists(item.Source))
                        {
                            PrivateFiles.MoveDirectory(item.Backup, item.Source);
                            if (preservedNewSource) WriteLog(log, "后台新建目录仍保留在 " + item.Recreated);
                        }
                        else if (sourceMoved)
                            throw new IOException("切换联接时原路径被其他程序重新创建。请先退出相关软件和自动更新程序。" +
                                "\n原路径：" + item.Source + "\nC 盘备份：" + item.Backup +
                                "\n已校验目标：" + item.Target + "\n待就位联接：" + item.PendingLink, ex);
                        if (PrivateFiles.PointsTo(item.PendingLink, item.Target))
                            Directory.Delete(PrivateFiles.Extended(item.PendingLink), false);
                        if (targetPromoted && !PrivateFiles.Exists(item.Staging))
                            PrivateFiles.MoveDirectory(item.Target, item.Staging);
                    }
                    finally
                    {
                        if (reservedEmpty)
                        {
                            if (!PrivateFiles.Exists(item.Target)) PrivateFiles.MoveDirectory(emptyTarget, item.Target);
                            else WriteLog(log, "原空目录暂存在 " + emptyTarget);
                        }
                    }
                    throw;
                }
                if (reservedEmpty)
                {
                    RemoveEmpty(emptyTarget);
                    if (PrivateFiles.Exists(emptyTarget)) WriteLog(log, "原目标目录保留在 " + emptyTarget);
                }
            }
        }

        private static void ReportPhase(Action<string> log, string phase)
        {
            WriteLog(log, PhaseProgressPrefix + phase);
        }

        private static void MoveSource(string source, string backup, Dictionary<string, bool> tree)
        {
            try { PrivateFiles.MoveDirectory(source, backup); }
            catch (IOException ex)
            {
                if ((ex.HResult & 0xffff) != 5) throw;
                foreach (string path in new[] { source }.Concat(tree.Keys.Select(entry => Path.Combine(source, entry))))
                {
                    int code = PrivateFiles.DeleteSharingError(path);
                    if (code == 32 || code == 33) throw PrivateFiles.OperationError("无法备份源目录", path, code);
                }
                throw;
            }
        }

        public void Restore(MigrationRecord item, Action<string> log = null)
        {
            ValidateRecord(item);
            using (Lock())
            {
                PrivateFiles.VerifyDirectory(Path.GetDirectoryName(item.Source));
                PrivateFiles.VerifyDirectory(item.Backup);
                bool hadLink = PrivateFiles.PointsTo(item.Source, item.Target);
                if (hadLink)
                {
                    WriteLog(log, "暂时移开目录联接 " + item.Source);
                    PrivateFiles.MoveDirectory(item.Source, item.PendingLink);
                }
                else if (PrivateFiles.Exists(item.Source))
                    throw new IOException("原路径已被占用，或联接目标有变化。两份数据已保留。");

                WriteLog(log, "恢复 C 盘备份 " + item.Backup + " → " + item.Source);
                try { PrivateFiles.MoveDirectory(item.Backup, item.Source); }
                catch
                {
                    if (hadLink && !PrivateFiles.Exists(item.Source))
                        PrivateFiles.MoveDirectory(item.PendingLink, item.Source);
                    throw;
                }
                if (PrivateFiles.PointsTo(item.PendingLink, item.Target))
                    Directory.Delete(PrivateFiles.Extended(item.PendingLink), false);
            }
        }

        public Cleanup.Result ReleaseBackup(MigrationRecord item, Action<string> log = null)
        {
            ValidateRecord(item);
            RequireNtfs(item.Target);
            using (Lock())
            {
                if (!PrivateFiles.PointsTo(item.Source, item.Target))
                    throw new IOException("原路径的联接已改动，已保留备份。");
                try { return ReleaseVerifiedBackup(item, item.Target, null, log); }
                catch (IOException)
                {
                    WriteLog(log, "确认现用软件正常后，可选择「直接删除 C 盘备份」，或把备份转存到目标盘。");
                    throw;
                }
            }
        }

        public Cleanup.Result DeleteBackup(MigrationRecord item, Action<string> log)
        {
            ValidateRecord(item);
            using (Lock())
            {
                if (!PrivateFiles.PointsTo(item.Source, item.Target))
                    throw new IOException("原路径的联接已改动，已保留备份。");
                PrivateFiles.VerifyDirectory(item.Target);
                ReportPhase(log, "统计待删除的 C 盘备份文件");
                var tree = ReadTree(item.Backup);
                var files = tree.Where(entry => !entry.Value).Select(entry =>
                {
                    string path = Path.Combine(item.Backup, entry.Key);
                    return new BackupFile { Original = path };
                }).ToList();
                WriteLog(log, "直接删除已确认的 C 盘备份 " + item.Backup);
                return RemoveBackupFiles(item, tree, files, file =>
                {
                    file.Before = PrivateFiles.ReadMigrationFile(file.Original, true, allowHardLinks: true);
                    return PrivateFiles.TryDelete(file.Original, file.Before, verifiedMigration: true, allowHardLinks: true);
                }, log);
            }
        }

        public Cleanup.Result ArchiveBackup(MigrationRecord item, Action<string> log = null)
        {
            ValidateRecord(item);
            RequireNtfs(item.Archive);
            using (Lock())
            {
                if (!PrivateFiles.PointsTo(item.Source, item.Target))
                    throw new IOException("原路径的联接已改动，已保留备份。");
                PrivateFiles.VerifyDirectory(item.Target);
                PrivateFiles.VerifyDirectory(Path.GetDirectoryName(item.Archive));
                if (Volume.ReadId(Path.GetPathRoot(item.Archive)) == Volume.ReadId(Program.DefaultRoot))
                    throw new IOException("备份需要转存到 C 盘以外的磁盘。");
                if (installed)
                {
                    InstalledMigration.RequireTarget(item.Target);
                    if (PrivateFiles.Exists(item.Archive)) InstalledMigration.RequireTarget(item.Archive);
                }
                if (PrivateFiles.Exists(item.Archive))
                {
                    WriteLog(log, "核对已存在的转存目录 " + item.Archive);
                    return ReleaseVerifiedBackup(item, item.Archive, null, log);
                }

                string staging = item.Archive + "." + Guid.NewGuid().ToString("N") + ".staging";
                try
                {
                    ReadTree(item.Backup);
                    WriteLog(log, "转存 C 盘备份 " + item.Backup + " → " + staging);
                    CreateCopyDirectory(item.Backup, staging);
                    Copy(item.Backup, staging, log);
                    if (installed) InstalledMigration.RequireTarget(staging);
                    return ReleaseVerifiedBackup(item, item.Archive, staging, log);
                }
                catch
                {
                    RemoveEmpty(staging);
                    if (PrivateFiles.Exists(staging)) WriteLog(log, "本次转存暂存于 " + staging);
                    throw;
                }
            }
        }

        private static void CreateCopyDirectory(string original, string copy)
        {
            PrivateFiles.CreateDirectory(copy);
            var acl = Directory.GetAccessControl(PrivateFiles.Extended(original), AccessControlSections.Access);
            acl.SetAccessRuleProtection(true, true);
            Directory.SetAccessControl(PrivateFiles.Extended(copy), acl);
        }

        private static Cleanup.Result ReleaseVerifiedBackup(MigrationRecord item, string target, string staging, Action<string> log)
        {
            var files = new List<BackupFile>();
            Dictionary<string, bool> tree = VerifyCopy(item.Backup, staging ?? target, staging == null, log, (path, copy) =>
            {
                var original = PrivateFiles.ReadMigrationFile(path, true);
                var destination = PrivateFiles.ReadMigrationFile(copy, false);
                string finalCopy = staging == null ? copy : target + copy.Substring(staging.Length);
                files.Add(new BackupFile { Original = path, Target = finalCopy, Before = original, Copy = destination });
            });
            if (staging != null)
            {
                WriteLog(log, "保存已校验的转存备份 " + target);
                PrivateFiles.MoveDirectory(staging, target);
            }
            if (!PrivateFiles.PointsTo(item.Source, item.Target))
                throw new IOException("原路径的联接已改动，已保留备份。");
            WriteLog(log, "释放已验证的备份文件 " + item.Backup);
            return RemoveBackupFiles(item, tree, files, TryRelease, log);
        }

        private static Cleanup.Result RemoveBackupFiles(MigrationRecord item, Dictionary<string, bool> tree,
            List<BackupFile> files, Func<BackupFile, bool> delete, Action<string> log)
        {
            if (!PrivateFiles.PointsTo(item.Source, item.Target))
                throw new IOException("原路径的联接已改动，已保留备份。");
            var result = new Cleanup.Result();
            var elapsed = Stopwatch.StartNew();
            int completed = 0;
            WriteLog(log, ReleaseProgressPrefix + "0 " + files.Count.ToString(CultureInfo.InvariantCulture));
            foreach (BackupFile file in files)
            {
                try
                {
                    if (delete(file))
                    {
                        result.Deleted++;
                        result.Bytes += file.Before.Size;
                    }
                    else
                    {
                        if (result.Skipped < 5) WriteLog(log, "无法释放，文件已发生变化：" + file.Original);
                        result.Skipped++;
                    }
                }
                catch (IOException ex)
                {
                    if (result.Skipped < 5) WriteLog(log, ex.Message);
                    result.Skipped++;
                }
                catch (UnauthorizedAccessException ex)
                {
                    if (result.Skipped < 5) WriteLog(log, "无法释放 " + file.Original + " · " + ex.Message);
                    result.Skipped++;
                }
                if (++completed == files.Count || elapsed.ElapsedMilliseconds >= 150)
                {
                    WriteLog(log, ReleaseProgressPrefix + completed.ToString(CultureInfo.InvariantCulture) + " " +
                        files.Count.ToString(CultureInfo.InvariantCulture));
                    elapsed.Restart();
                }
            }
            ReportPhase(log, "整理空备份目录");
            foreach (var entry in tree.Where(entry => entry.Value).OrderByDescending(entry => entry.Key.Length))
                RemoveEmpty(Path.Combine(item.Backup, entry.Key));
            RemoveEmpty(item.Backup);
            if (PrivateFiles.Exists(item.Backup)) WriteLog(log, "仍保留的 C 盘备份：" + item.Backup);
            return result;
        }

        private sealed class BackupFile
        {
            public string Original, Target;
            public PrivateFiles.Info Before, Copy;
        }

        private static bool TryRelease(BackupFile file)
        {
            using (PrivateFiles.OpenForVerification(file.Target, "::$DATA"))
            {
                var current = PrivateFiles.ReadMigrationFile(file.Target, false);
                return file.Copy.Matches(current) &&
                    PrivateFiles.TryDelete(file.Original, file.Before, verifiedMigration: true);
            }
        }

        private static void RemoveEmpty(string path)
        {
            try { PrivateFiles.VerifyDirectory(path); Directory.Delete(PrivateFiles.Extended(path), false); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private string ValidateSource(string value)
        {
            string source = PrivateFiles.FullPath(value);
            if (installed ? !InstalledFolders.IsAppFolder(source) : !IsUserCandidate(source))
                throw new IOException("请选择 C 盘当前用户目录里的单个软件配置或缓存文件夹。");
            RequireNtfs(source);
            return source;
        }

        public bool IsUserCandidate(string source)
        {
            if (!PrivateFiles.Below(source, profile) || Path.GetPathRoot(source) != Program.DefaultRoot ||
                source.IndexOf(".DiskDelta-", profile.Length, StringComparison.OrdinalIgnoreCase) >= 0) return false;
            string[] parts = source.Substring(profile.Length + 1).Split('\\');
            bool appData = parts.Length >= 3 && parts[0].Equals("AppData", StringComparison.OrdinalIgnoreCase) &&
                new[] { "Local", "Roaming", "LocalLow" }.Contains(parts[1], StringComparer.OrdinalIgnoreCase) &&
                !Protected.Contains(parts[2]);
            bool dotFolder = parts[0].StartsWith(".", StringComparison.Ordinal) && !Protected.Contains(parts[0]);
            bool nestedDotFolder = parts.Length >= 2 &&
                new[] { ".config", ".cache" }.Contains(parts[0], StringComparer.OrdinalIgnoreCase) && !Protected.Contains(parts[1]);
            return appData || dotFolder || nestedDotFolder;
        }

        private void ValidateRecord(MigrationRecord item)
        {
            Guid id;
            if (item == null || item.Installed != installed || !Guid.TryParseExact(item.Id, "N", out id) ||
                ValidateSource(item.Source) != item.Source || PrivateFiles.FullPath(item.Target) != item.Target ||
                item.Target.Length == 3 ||
                Path.GetPathRoot(item.Target) == Program.DefaultRoot ||
                (installed && !string.Equals(InstalledMigration.TargetPath(item.Source, Path.GetPathRoot(item.Target)),
                    item.Target, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("无法校验迁移记录路径。");
        }

        internal static void RequireNtfs(string path)
        {
            var drive = new DriveInfo(Path.GetPathRoot(path));
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady ||
                !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                throw new IOException("迁移需要已连接的固定 NTFS 磁盘：" + drive.Name);
        }

        private FileStream Lock()
        {
            Directory.CreateDirectory(journal);
            return new FileStream(Path.Combine(journal, "move.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }

        private void Save(MigrationRecord item)
        {
            string path = Path.Combine(journal, item.Id + ".xml");
            string temp = path + ".tmp";
            using (var output = File.Create(temp)) Serializer.Serialize(output, item);
            File.Move(temp, path);
        }

        private static Dictionary<string, bool> ReadTree(string root)
        {
            var result = new Dictionary<string, bool>(StringComparer.Ordinal);
            var folders = new Stack<string>();
            folders.Push(root);
            while (folders.Count > 0)
            {
                string parent = folders.Pop();
                PrivateFiles.VerifyDirectory(parent);
                if (PrivateFiles.Streams(parent).Any(name => name != "::$DATA"))
                    throw new IOException("目录包含额外数据流，已保留原始数据：" + parent);
                foreach (string path in Entries(parent))
                {
                    FileAttributes attrs = File.GetAttributes(PrivateFiles.Extended(path));
                    if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Encrypted)) != 0)
                        throw new IOException("发现链接、云占位或加密文件：" + path);
                    bool directory = (attrs & FileAttributes.Directory) != 0;
                    result.Add(path.Substring(root.Length + 1), directory);
                    if (directory) folders.Push(path);
                }
            }
            return result;
        }

        private static IEnumerable<string> Entries(string directory)
        {
            return Directory.EnumerateFileSystemEntries(PrivateFiles.Extended(directory))
                .Select(path => path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path);
        }

        internal static void WriteLog(Action<string> log, string message)
        {
            if (log != null) log(message);
        }

        private static void Copy(string source, string target, Action<string> log)
        {
            string robocopy = Path.Combine(Environment.SystemDirectory, "robocopy.exe");
            string arguments = "\"" + source + "\" \"" + target + "\" /E /COPY:DATS /DCOPY:DAT /SL /XJ /R:0 /W:0 /NFL /NDL /NJH /NP";
            var outputEncoding = Encoding.GetEncoding((int)GetOEMCP());
            WriteLog(log, "命令 \"" + robocopy + "\" " + arguments);
            WriteLog(log, CopyProgressPrefix + "0");
            try
            {
                using (var process = Process.Start(new ProcessStartInfo(robocopy, arguments)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = outputEncoding, StandardErrorEncoding = outputEncoding
                }))
                {
                    var tail = new Queue<string>();
                    int windowsError = 0;
                    string errorLine = null;
                    var errorCodePattern = new Regex(@"\((?:0x)([0-9a-fA-F]{8})\)");
                    DataReceivedEventHandler read = delegate(object sender, DataReceivedEventArgs e)
                    {
                        if (string.IsNullOrWhiteSpace(e.Data)) return;
                        lock (tail)
                        {
                            tail.Enqueue(e.Data.Trim());
                            if (tail.Count > 12) tail.Dequeue();
                            if (windowsError == 0)
                            {
                                Match error = errorCodePattern.Match(e.Data);
                                if (error.Success)
                                {
                                    windowsError = Convert.ToInt32(error.Groups[1].Value, 16);
                                    errorLine = e.Data.Trim();
                                }
                            }
                        }
                        WriteLog(log, e.Data.Trim());
                    };
                    process.OutputDataReceived += read;
                    process.ErrorDataReceived += read;
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    var elapsed = Stopwatch.StartNew();
                    while (!process.WaitForExit(1000))
                        WriteLog(log, CopyProgressPrefix + ((int)elapsed.Elapsed.TotalSeconds).ToString(CultureInfo.InvariantCulture));
                    process.WaitForExit();
                    WriteLog(log, "Robocopy 退出代码 " + process.ExitCode);
                    if (process.ExitCode >= 8)
                    {
                        string step = "Robocopy 复制失败（退出代码 " + process.ExitCode + "）";
                        if (windowsError != 0) throw PrivateFiles.OperationError(step, errorLine, windowsError);
                        string text = string.Join(Environment.NewLine, tail);
                        throw new IOException(step + "\n" + source + " → " + target + "\n" + text);
                    }
                }
            }
            finally { WriteLog(log, CopyProgressPrefix + "-1"); }
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetOEMCP();

        private static Dictionary<string, bool> VerifyCopy(string source, string target, bool permitExtraTargetEntries,
            Action<string> log, Action<string, string> captureFile = null)
        {
            WriteLog(log, "使用 SHA-256 校验两份目录的文件内容及数据流");
            ReportVerification(log, 0, -1);
            int count = 0;
            Dictionary<string, bool> original;
            try
            {
                original = ReadTree(source);
                var copy = ReadTree(target);
                if (!permitExtraTargetEntries && original.Count != copy.Count)
                    throw new IOException("两份目录的项目数量不同，已保留原始数据。");
                foreach (var entry in original)
                {
                    bool isDirectory;
                    if (!copy.TryGetValue(entry.Key, out isDirectory) || isDirectory != entry.Value)
                        throw new IOException("目标缺少对应" + (entry.Value ? "目录" : "文件") +
                            "，已保留原始数据：" + Path.Combine(target, entry.Key));
                }
                int total = original.Count(entry => !entry.Value);
                ReportVerification(log, 0, total);
                using (SHA256 hash = new SHA256Cng())
                {
                    var elapsed = Stopwatch.StartNew();
                    var hashBuffer = new byte[128 * 1024];
                    var streamInfo = new byte[4096];
                    foreach (var entry in original)
                    {
                        if (entry.Value) continue;
                        string left = Path.Combine(source, entry.Key);
                        string right = Path.Combine(target, entry.Key);
                        if (captureFile != null) captureFile(left, right);
                        const string mainStream = "::$DATA";
                        string[] streams;
                        using (var input = PrivateFiles.OpenForVerification(left, mainStream))
                        using (var duplicate = PrivateFiles.OpenForVerification(right, mainStream))
                        {
                            streams = PrivateFiles.VerificationStreams(input, left, streamInfo);
                            if (!new HashSet<string>(streams, StringComparer.Ordinal).SetEquals(
                                PrivateFiles.VerificationStreams(duplicate, right, streamInfo)))
                                throw new IOException("文件数据流不同：" + entry.Key);
                            VerifyStream(input, duplicate, hash, hashBuffer, entry.Key);
                        }
                        foreach (string stream in streams.Where(name => name != mainStream))
                            using (var input = PrivateFiles.OpenForVerification(left, stream))
                            using (var duplicate = PrivateFiles.OpenForVerification(right, stream))
                                VerifyStream(input, duplicate, hash, hashBuffer, entry.Key + stream);
                        count++;
                        if (count == total || elapsed.ElapsedMilliseconds >= 150)
                        {
                            ReportVerification(log, count, total);
                            elapsed.Restart();
                        }
                    }
                }
            }
            finally { ReportVerification(log, -1, 0); }
            WriteLog(log, "校验完成 · " + count.ToString("N0") + " 个文件");
            return original;
        }

        private static void VerifyStream(Stream input, Stream copy, HashAlgorithm hash, byte[] buffer, string path)
        {
            if (input.Length != copy.Length || !Digest(input, hash, buffer).SequenceEqual(Digest(copy, hash, buffer)))
                throw new IOException("目标文件内容不同，已保留原始数据：" + path);
        }

        private static byte[] Digest(Stream stream, HashAlgorithm hash, byte[] buffer)
        {
            hash.Initialize();
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                hash.TransformBlock(buffer, 0, read, null, 0);
            hash.TransformFinalBlock(buffer, 0, 0);
            return hash.Hash;
        }

        private static void ReportVerification(Action<string> log, int count, int total)
        {
            WriteLog(log, VerificationProgressPrefix + count.ToString(CultureInfo.InvariantCulture) + " " +
                total.ToString(CultureInfo.InvariantCulture));
        }
    }
}
