using ShimmerChatLib.Storage;

namespace ShimmerChat.Singletons.Storage
{
    /// <summary>
    /// Tauri 桌面壳的旧数据目录迁移：旧版把 <c>Data/</c> 放在 sidecar 旁边（安装目录），
    /// 新版改到用户目录下的 <c>Data/</c>。仅由 Tauri 启动路径调用。
    /// <para>
    /// 只在目标尚未有数据时把旧目录完整复制到同级临时目录，再原子改名为目标；
    /// 旧目录保留不删除。目标已有数据时跳过，避免旧安装副本覆盖新数据。
    /// </para>
    /// </summary>
    public static class TauriDataRootMigrator
    {
        /// <summary>
        /// 把 <paramref name="legacyRoot"/> 完整复制到 <paramref name="paths"/> 的数据根。
        /// 执行了迁移返回 true；源不存在、源目标相同或目标已有数据返回 false。
        /// 中途失败会清理临时目录并抛出带源/目标路径的异常，不会留下半份目标数据。
        /// </summary>
        public static bool Migrate(string legacyRoot, DataPaths paths, Action<string>? log = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(legacyRoot);
            ArgumentNullException.ThrowIfNull(paths);

            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacyRoot));
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root));
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (string.Equals(source, target, comparison))
            {
                log?.Invoke($"Tauri 数据目录已经是目标用户目录（{target}），无需迁移。");
                return false;
            }

            if (!Directory.Exists(source))
            {
                return false;
            }

            if (File.Exists(target))
            {
                throw new InvalidOperationException(
                    $"无法迁移 Tauri 旧数据目录：目标路径 {target} 已被文件占用。请先移走该文件后重试。");
            }

            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                log?.Invoke($"用户数据目录已有数据（{target}），跳过从 {source} 的迁移。");
                return false;
            }

            var parent = Path.GetDirectoryName(target);
            if (string.IsNullOrEmpty(parent))
            {
                throw new InvalidOperationException(
                    $"无法迁移 Tauri 旧数据目录：目标路径 {target} 没有父目录。");
            }

            // 与目标同级的临时目录保证最后一步改名在同一卷内原子完成；目录名带 GUID 避免并发启动互相覆盖。
            var staging = Path.Combine(parent, $".{Path.GetFileName(target)}.migrating-{Guid.NewGuid():N}");
            Exception? failure = null;
            string? failureMessage = null;

            try
            {
                Directory.CreateDirectory(parent);
                CopyDirectory(source, staging);

                if (Directory.Exists(target))
                {
                    // 目标可能是启动器预先创建的空目录；只有确认仍为空才替换，有其他进程写入时保留现有数据。
                    if (Directory.EnumerateFileSystemEntries(target).Any())
                    {
                        log?.Invoke($"用户数据目录在迁移期间已由其他进程写入（{target}），保留现有数据并放弃本次迁移。");
                        return false;
                    }

                    Directory.Delete(target, recursive: false);
                }

                Directory.Move(staging, target);
                log?.Invoke($"已把 Tauri 旧数据目录从 {source} 复制到用户目录 {target}（旧目录保留，可自行清理）。");
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = ex;
                failureMessage = $"迁移 Tauri 旧数据目录失败：{source} → {target}。{ex.Message}";
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    try
                    {
                        Directory.Delete(staging, recursive: true);
                    }
                    catch (Exception cleanupException) when (failure is not null)
                    {
                        failure = new AggregateException(failure, cleanupException);
                        failureMessage = $"{failureMessage} 清理临时目录 {staging} 也失败：{cleanupException.Message}";
                    }
                    catch (Exception cleanupException)
                    {
                        // 复制/改名都成功了却清理不掉临时目录，属于异常状态，不能当作迁移成功静默返回。
                        throw new InvalidOperationException(
                            $"Tauri 旧数据迁移已写入 {target}，但清理临时目录 {staging} 失败：{cleanupException.Message}",
                            cleanupException);
                    }
                }
            }

            throw new InvalidOperationException(failureMessage!, failure);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, directory);
                Directory.CreateDirectory(Path.Combine(destination, relative));
            }

            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                var copiedFile = Path.Combine(destination, relative);
                File.Copy(file, copiedFile, overwrite: false);

                // File.Copy 会保留只读属性/权限位；旧安装目录里的文件可能对当前用户只读，
                // 若不恢复写权限，迁到用户目录后的数据库仍然无法打开写入。
                MakeUserWritable(copiedFile);
            }
        }

        private static void MakeUserWritable(string file)
        {
            if (OperatingSystem.IsWindows())
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                return;
            }

            var mode = File.GetUnixFileMode(file);
            if ((mode & UnixFileMode.UserWrite) == 0)
                File.SetUnixFileMode(file, mode | UnixFileMode.UserWrite);
        }
    }
}
