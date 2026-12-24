using System;
using System.IO;
using System.Text.Json;
using BlueLobby.Core;
using Xunit;

namespace BlueLobby.UnitTests;

public sealed class CoreSafetyTests
{
    [Fact] public void PathSafety_RejectsOutsidePath()
    {
        string root=Path.Combine(Path.GetTempPath(),"BlueLobbyUnit-"+Guid.NewGuid().ToString("N"));
        Assert.True(PathSafety.IsInside(root,Path.Combine(root,"game.exe")));
        Assert.False(PathSafety.IsInside(root,root+"-outside/game.dll"));
    }

    [Fact] public void BinaryArchitecture_DetectsPeAndElf()
    {
        Assert.Equal(BinaryArchitecture.X64,BinaryArchitectureDetector.Detect(BuildPe(0x8664)));
        Assert.Equal(BinaryArchitecture.X86,BinaryArchitectureDetector.Detect(BuildPe(0x014c)));
        Assert.Equal(BinaryArchitecture.X64,BinaryArchitectureDetector.Detect(BuildElf(0x3E)));
    }

    [Fact] public void CompatDatabase_KeepsSeedDataOnInvalidJson()
    {
        var db=new CompatDatabase(); int count=db.All().Count;
        db.LoadFromJson("not-json");
        Assert.Equal(count,db.All().Count);
    }

    [Fact]
    public void ManifestStore_PersistsLegacyMigrationTransactionId()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "BlueLobbyUnit-" + Guid.NewGuid().ToString("N"));
        string gameDir = Path.Combine(baseDir, "game");
        Directory.CreateDirectory(gameDir);
        try
        {
            string target = Path.Combine(gameDir, "steam_api64.dll");
            string backup = target + ".bak";
            File.WriteAllBytes(target, new byte[] { 4, 5, 6 });
            File.WriteAllBytes(backup, new byte[] { 1, 2, 3 });

            var store = new PatchManifestStore(
                Path.Combine(baseDir, "settings", "settings.json"),
                Path.Combine(baseDir, "manifests"),
                Path.Combine(baseDir, "app.log"));
            string legacyManifest = JsonSerializer.Serialize(new
            {
                SchemaVersion = 1,
                GameDir = gameDir,
                Entries = new[]
                {
                    new { DllPath = target, BackupPath = backup, Is64Bit = true }
                }
            });
            File.WriteAllText(store.GetManifestPath(gameDir), legacyManifest);

            ManifestReadResult first = store.ReadManifest(gameDir);
            ManifestReadResult second = store.ReadManifest(gameDir);

            Assert.True(first.Valid, first.Error);
            Assert.True(second.Valid, second.Error);
            Assert.NotNull(first.Manifest);
            Assert.NotNull(second.Manifest);
            Assert.Equal(2, first.Manifest!.SchemaVersion);
            Assert.Equal(first.Manifest.TransactionId, second.Manifest!.TransactionId);
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ManifestStore_RejectsCreatedDirectoryFilePathCollision()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "BlueLobbyUnit-" + Guid.NewGuid().ToString("N"));
        string gameDir = Path.Combine(baseDir, "game");
        Directory.CreateDirectory(gameDir);
        try
        {
            var store = new PatchManifestStore(
                Path.Combine(baseDir, "settings", "settings.json"),
                Path.Combine(baseDir, "manifests"),
                Path.Combine(baseDir, "app.log"));
            string samePath = Path.Combine(gameDir, "steam_settings");
            var manifest = new PatchManifest
            {
                SchemaVersion = 2,
                TransactionId = Guid.NewGuid().ToString("N"),
                GameDir = gameDir,
                CreatedDirectories = { samePath },
                CreatedFiles = { samePath }
            };

            Assert.Throws<InvalidDataException>(() => store.SaveManifest(manifest));
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ManifestStore_RejectsBackupPathAliasingRestoreTarget()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "BlueLobbyUnit-" + Guid.NewGuid().ToString("N"));
        string gameDir = Path.Combine(baseDir, "game");
        Directory.CreateDirectory(gameDir);
        try
        {
            var store = new PatchManifestStore(
                Path.Combine(baseDir, "settings", "settings.json"),
                Path.Combine(baseDir, "manifests"),
                Path.Combine(baseDir, "app.log"));
            string target = Path.Combine(gameDir, "steam_api64.dll");
            var manifest = new PatchManifest
            {
                SchemaVersion = 2,
                TransactionId = Guid.NewGuid().ToString("N"),
                GameDir = gameDir,
                Entries =
                {
                    new PatchEntry
                    {
                        DllPath = target,
                        BackupPath = target,
                        OriginalSha256 = new string('a', 64),
                        BackupSha256 = new string('a', 64),
                        PatchedSha256 = new string('b', 64),
                    }
                }
            };

            Assert.Throws<InvalidDataException>(() => store.SaveManifest(manifest));
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WriteBytesDurably_PreservesExistingLinuxFileMode()
    {
        if (!OperatingSystem.IsLinux()) return;

        string dir = Path.Combine(Path.GetTempPath(), "BlueLobbyUnit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "managed-file.bin");
        try
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            UnixFileMode expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(path, expected);

            FileIntegrity.WriteBytesDurably(path, new byte[] { 4, 5, 6 });

            Assert.Equal(expected, File.GetUnixFileMode(path));
            Assert.Equal(new byte[] { 4, 5, 6 }, File.ReadAllBytes(path));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static byte[] BuildPe(ushort machine)
    {
        byte[] d=new byte[512]; d[0]=(byte)'M'; d[1]=(byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(d,0x3C); d[0x80]=(byte)'P'; d[0x81]=(byte)'E';
        BitConverter.GetBytes(machine).CopyTo(d,0x84); return d;
    }

    private static byte[] BuildElf(ushort machine)
    {
        byte[] d=new byte[128]; d[0]=0x7F; d[1]=(byte)'E'; d[2]=(byte)'L'; d[3]=(byte)'F'; d[4]=2; d[5]=1;
        BitConverter.GetBytes(machine).CopyTo(d,18); return d;
    }
}
