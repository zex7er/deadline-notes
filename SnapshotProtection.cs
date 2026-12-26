using System.Security.Cryptography;

namespace DeadlineNotes;

/// <summary>
/// Protection for one local snapshot or attachment. The independent random recovery key
/// belongs outside the data folder. No migration of existing files is performed here.
/// </summary>
internal static class SnapshotProtection
{
    internal sealed record Envelope(byte[] LocalKey, byte[] RecoverySlot, byte[] Payload);
    private static ReadOnlySpan<byte> Context => "DeadlineNotes/snapshot/v1"u8;

    internal static Envelope Protect(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> recoveryKey)
    {
        if (recoveryKey.Length != 32 || plaintext.Length > NoteStore.FileLimit)
            throw new ArgumentException("Invalid snapshot or recovery key length.");
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            return new(ProtectedData.Protect(key, Context.ToArray(), DataProtectionScope.CurrentUser),
                Seal(key, recoveryKey), Seal(plaintext, key));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static byte[] Restore(Envelope envelope, ReadOnlySpan<byte> recoveryKey = default)
    {
        var key = recoveryKey.IsEmpty
            ? ProtectedData.Unprotect(envelope.LocalKey, Context.ToArray(), DataProtectionScope.CurrentUser)
            : Open(envelope.RecoverySlot, recoveryKey);
        try { return Open(envelope.Payload, key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Seal(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key)
    {
        using var cipher = new AesGcm(key, 16);
        var buffer = new byte[28 + data.Length];
        RandomNumberGenerator.Fill(buffer.AsSpan(0, 12));
        cipher.Encrypt(buffer.AsSpan(0, 12), data, buffer.AsSpan(28), buffer.AsSpan(12, 16), Context);
        return buffer;
    }

    private static byte[] Open(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key)
    {
        if (key.Length != 32 || data.Length < 28 || data.Length > NoteStore.FileLimit + 28)
            throw new CryptographicException();
        using var cipher = new AesGcm(key, 16);
        var result = new byte[data.Length - 28];
        cipher.Decrypt(data[..12], data[28..], data.Slice(12, 16), result, Context);
        return result;
    }

    internal static void SelfTest()
    {
        var recovery = RandomNumberGenerator.GetBytes(32);
        try
        {
            var data = "Synthetic snapshot"u8;
            var envelope = Protect(data, recovery);
            if (!data.SequenceEqual(Restore(envelope)) ||
                !data.SequenceEqual(Restore(envelope with { LocalKey = [] }, recovery)))
                throw new InvalidOperationException("Snapshot round-trip failed.");
            envelope.Payload[^1] ^= 1;
            try { Restore(envelope, recovery); }
            catch (CryptographicException) { return; }
            throw new InvalidOperationException("Corrupted snapshot accepted.");
        }
        finally { CryptographicOperations.ZeroMemory(recovery); }
    }
}
