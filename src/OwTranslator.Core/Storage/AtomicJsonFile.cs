using System.Text.Json;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OwTranslator.Core.Storage;

internal static class AtomicJsonFile
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    internal static string Quarantine(string path, byte[] original, string? backupBasePath = null)
    {
        const uint readAndDelete = 0x80000000 /* GENERIC_READ */ | 0x00010000 /* DELETE */;
        using var handle = OpenForRecovery(path, readAndDelete, FileShare.Read, 0, FileMode.Open, 0, 0);
        if (handle.IsInvalid) throw new IOException($"Could not lock the configuration for recovery ({Marshal.GetLastPInvokeError()}).");
        using var stream = new FileStream(handle, FileAccess.Read);
        byte[] current = new byte[original.Length];
        try
        {
            if (stream.Length != current.Length)
                throw new IOException("The configuration changed during recovery.");
            stream.ReadExactly(current);
            if (!current.AsSpan().SequenceEqual(original))
                throw new IOException("The configuration changed during recovery.");
        }
        finally { CryptographicOperations.ZeroMemory(current); }

        using var backup = EnsureProtectedBackup(backupBasePath ?? path, original);
        byte deleteOnClose = 1; // FILE_DISPOSITION_INFO.DeleteFile is a native BOOLEAN.
        if (!SetFileInformationByHandle(handle, 4 /* FileDispositionInfo */, ref deleteOnClose, sizeof(byte)))
            throw new IOException($"Could not isolate the configuration ({Marshal.GetLastPInvokeError()}).");
        // Keep the verified backup protected from replacement until closing the source.
        stream.Dispose();
        return Path.GetFileName(backup.Name);
    }

    private static FileStream EnsureProtectedBackup(string basePath, byte[] original)
    {
        foreach (string candidate in Directory.EnumerateFiles(Path.GetDirectoryName(basePath)!,
            Path.GetFileName(basePath) + ".dpapi-backup-*"))
        {
            try { if (OpenVerifiedBackup(candidate, original) is { } verified) return verified; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // Only a readable backup for this Windows user can authorize removing the original.
            }
        }

        string backup = $"{basePath}.dpapi-backup-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        byte[] encrypted = ProtectedData.Protect(original, null, DataProtectionScope.CurrentUser);
        WriteAtomic(backup, output => output.Write(encrypted));
        return OpenVerifiedBackup(backup, original) ?? throw new IOException("The recovery backup changed during creation.");
    }

    private static FileStream? OpenVerifiedBackup(string path, byte[] original)
    {
        FileStream? stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            long length = stream.Length;
            if (length > Math.Min(Array.MaxLength, original.LongLength + 65_536)) return null;
            byte[] encrypted = new byte[(int)length];
            stream.ReadExactly(encrypted);
            byte[] recovered = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                if (!recovered.AsSpan().SequenceEqual(original)) return null;
                var verified = stream;
                stream = null;
                return verified;
            }
            finally { CryptographicOperations.ZeroMemory(recovered); }
        }
        finally { stream?.Dispose(); }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenForRecovery(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref byte value, uint size);

    internal static void Write<T>(string path, T value) =>
        WriteAtomic(path, stream => JsonSerializer.Serialize(stream, value, Options), overwrite: true);

    internal static string MigrationPath(string path) => path + ".migrating";

    internal static bool Migrate<T>(string path, byte[] original, T value)
    {
        string staged = MigrationPath(path);
        Write(staged, value);
        Quarantine(path, original);
        return PublishMigration(path);
    }

    internal static bool PublishMigration(string path)
    {
        string staged = MigrationPath(path);
        try { File.Move(staged, path, overwrite: false); return true; }
        catch (IOException) when (File.Exists(path))
        {
            File.Delete(staged);
            return false;
        }
    }

    private static void WriteAtomic(string path, Action<FileStream> write, bool overwrite = false)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally { File.Delete(temporary); }
    }
}

