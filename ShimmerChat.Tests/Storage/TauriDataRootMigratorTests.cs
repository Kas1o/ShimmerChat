using FluentAssertions;
using ShimmerChat.Singletons.Storage;
using ShimmerChatLib.Storage;
using Xunit;

namespace ShimmerChat.Tests.Storage;

/// <summary>
/// 旧版 Tauri 把数据放在安装目录的 Data/，新版迁到用户目录。迁移必须完整复制、保留旧目录、
/// 不覆盖用户目录已有数据，失败时清理临时目录并显式报错。
/// </summary>
public sealed class TauriDataRootMigratorTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "shimmer-tauri-data-migration", Guid.NewGuid().ToString("N"));

    public TauriDataRootMigratorTests()
    {
        Directory.CreateDirectory(_root);
    }

    private string LegacyRoot => Path.Combine(_root, "install", "shimmer-server", "Data");

    private string UserDataRoot => Path.Combine(_root, "home", ".local", "share", "com.shimmerchat.desktop", "Data");

    [Fact]
    public void Migrate_LegacyRootExists_CopiesCompleteTreeAndKeepsSource()
    {
        WriteFile(LegacyRoot, "storage_settings.json", "{\"SchemaVersion\":1}");
        WriteFile(Path.Combine(LegacyRoot, "LiteDB"), "kvdata.db", "database-bytes");
        WriteFile(Path.Combine(LegacyRoot, "LocalFileStorage", "kvdata", "Space1"), "key1.json", "value-1");
        WriteFile(Path.Combine(LegacyRoot, "LocalFileStorage", "chat_message"), "nested.json", "{}");
        WriteFile(Path.Combine(LegacyRoot, "UserUploadImage"), "avatar.png", "png");
        WriteFile(LegacyRoot, ".layout_migration", "{\"LayoutVersion\":2}");
        Directory.CreateDirectory(Path.Combine(LegacyRoot, "empty-subdir"));
        var messages = new List<string>();

        var migrated = TauriDataRootMigrator.Migrate(LegacyRoot, new DataPaths(UserDataRoot), messages.Add);

        migrated.Should().BeTrue();
        File.ReadAllText(Path.Combine(UserDataRoot, "storage_settings.json")).Should().Be("{\"SchemaVersion\":1}");
        File.ReadAllText(Path.Combine(UserDataRoot, "LiteDB", "kvdata.db")).Should().Be("database-bytes");
        File.ReadAllText(Path.Combine(UserDataRoot, "LocalFileStorage", "kvdata", "Space1", "key1.json")).Should().Be("value-1");
        File.ReadAllText(Path.Combine(UserDataRoot, "LocalFileStorage", "chat_message", "nested.json")).Should().Be("{}");
        File.ReadAllText(Path.Combine(UserDataRoot, "UserUploadImage", "avatar.png")).Should().Be("png");
        File.ReadAllText(Path.Combine(UserDataRoot, ".layout_migration")).Should().Be("{\"LayoutVersion\":2}");
        Directory.Exists(Path.Combine(UserDataRoot, "empty-subdir")).Should().BeTrue();

        // 旧目录原样保留，用户确认新目录无误后可自行清理。
        File.ReadAllText(Path.Combine(LegacyRoot, "LiteDB", "kvdata.db")).Should().Be("database-bytes");
        Directory.GetFileSystemEntries(Path.GetDirectoryName(UserDataRoot)!, ".Data.migrating-*").Should().BeEmpty();
        messages.Should().ContainSingle(message => message.Contains("复制到用户目录"));
    }

    [Fact]
    public void Migrate_TargetAlreadyHasData_SkipsWithoutOverwriting()
    {
        WriteFile(LegacyRoot, "storage_settings.json", "old");
        WriteFile(LegacyRoot, "old-only.txt", "old");
        WriteFile(UserDataRoot, "storage_settings.json", "new");
        var messages = new List<string>();

        var migrated = TauriDataRootMigrator.Migrate(LegacyRoot, new DataPaths(UserDataRoot), messages.Add);

        migrated.Should().BeFalse();
        File.ReadAllText(Path.Combine(UserDataRoot, "storage_settings.json")).Should().Be("new");
        File.Exists(Path.Combine(UserDataRoot, "old-only.txt")).Should().BeFalse();
        messages.Should().ContainSingle(message => message.Contains("已有数据"));
    }

    [Fact]
    public void Migrate_TargetIsEmptyDirectory_ReplacesItWithCopiedData()
    {
        WriteFile(LegacyRoot, "storage_settings.json", "legacy");
        Directory.CreateDirectory(UserDataRoot);

        var migrated = TauriDataRootMigrator.Migrate(LegacyRoot, new DataPaths(UserDataRoot));

        migrated.Should().BeTrue();
        File.ReadAllText(Path.Combine(UserDataRoot, "storage_settings.json")).Should().Be("legacy");
    }

    [Fact]
    public void Migrate_ReadOnlyLegacyFiles_BecomeWritableInUserDirectory()
    {
        WriteFile(LegacyRoot, "storage_settings.json", "legacy");
        var legacyDatabase = Path.Combine(LegacyRoot, "LiteDB", "kvdata.db");
        WriteFile(Path.GetDirectoryName(legacyDatabase)!, "kvdata.db", "database-bytes");
        MakeReadOnly(legacyDatabase);

        var migrated = TauriDataRootMigrator.Migrate(LegacyRoot, new DataPaths(UserDataRoot));

        migrated.Should().BeTrue();
        var copiedDatabase = Path.Combine(UserDataRoot, "LiteDB", "kvdata.db");
        using var stream = new FileStream(copiedDatabase, FileMode.Open, FileAccess.Write, FileShare.None);
        stream.WriteByte(1);
        File.ReadAllText(Path.Combine(UserDataRoot, "storage_settings.json")).Should().Be("legacy");
    }

    [Fact]
    public void Migrate_SourceMissing_ReturnsFalseWithoutCreatingTarget()
    {
        var migrated = TauriDataRootMigrator.Migrate(LegacyRoot, new DataPaths(UserDataRoot));

        migrated.Should().BeFalse();
        Directory.Exists(UserDataRoot).Should().BeFalse();
    }

    [Fact]
    public void Migrate_SameSourceAndTarget_Skips()
    {
        WriteFile(UserDataRoot, "storage_settings.json", "same");

        var migrated = TauriDataRootMigrator.Migrate(UserDataRoot, new DataPaths(UserDataRoot));

        migrated.Should().BeFalse();
        File.ReadAllText(Path.Combine(UserDataRoot, "storage_settings.json")).Should().Be("same");
    }

    [Fact]
    public void Migrate_TargetOccupiedByFile_ThrowsWithTargetPath()
    {
        WriteFile(LegacyRoot, "storage_settings.json", "legacy");
        Directory.CreateDirectory(Path.GetDirectoryName(UserDataRoot)!);
        File.WriteAllText(UserDataRoot, "not a directory");

        var act = () => TauriDataRootMigrator.Migrate(LegacyRoot, new DataPaths(UserDataRoot));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage($"*{UserDataRoot}*已被文件占用*");
    }

    [Fact]
    public void Migrate_UnwritableTargetParent_ThrowsExplicitErrorAndLeavesNoStagingDirectory()
    {
        WriteFile(LegacyRoot, "storage_settings.json", "legacy");
        var blockedParent = Path.Combine(_root, "blocked");
        File.WriteAllText(blockedParent, "not a directory");
        var targetRoot = Path.Combine(blockedParent, "Data");

        var act = () => TauriDataRootMigrator.Migrate(LegacyRoot, new DataPaths(targetRoot));

        var exception = act.Should().Throw<InvalidOperationException>().Which;
        exception.Message.Should().Contain(LegacyRoot).And.Contain(targetRoot);
        exception.InnerException.Should().NotBeNull();
        File.ReadAllText(blockedParent).Should().Be("not a directory");
    }

    private static void WriteFile(string directory, string fileName, string content)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, fileName), content);
    }

    private static void MakeReadOnly(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            return;
        }

        File.SetUnixFileMode(file, File.GetUnixFileMode(file) & ~UnixFileMode.UserWrite);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // 清理失败不影响断言
        }
    }
}
