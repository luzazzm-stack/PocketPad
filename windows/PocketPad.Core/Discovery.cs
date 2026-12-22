using System.Security.Cryptography;
using System.Text;

namespace PocketPad.Core;

/// <summary>
/// LAN discovery (PROTOCOL.md "Discovery"). A phone that already knows the
/// pairing code but not the PC's current address broadcasts a request carrying
/// the code's fingerprint; only the PC holding that code answers, and the
/// phone takes the address the answer came from. The code itself never goes
/// on the wire.
/// </summary>
public static class Discovery
{
    public const byte Magic = 0x44;   // 'D'
    public const byte Version = 0x01;
    public const byte KindRequest = 0x00;
    public const byte KindReply = 0x01;
    public const int Size = 8;

    /// <summary>First 4 bytes of SHA-256 of the UTF-8 pairing code.</summary>
    public static byte[] Fingerprint(string token) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(token))[..4];

    public static byte[] Encode(byte kind, ReadOnlySpan<byte> fingerprint)
    {
        var b = new byte[Size];
        b[0] = Magic; b[1] = Version; b[2] = kind; b[3] = 0;
        fingerprint[..4].CopyTo(b.AsSpan(4));
        return b;
    }

    /// <summary>True when <paramref name="buf"/> is a discovery request for <paramref name="fingerprint"/>.</summary>
    public static bool IsRequestFor(ReadOnlySpan<byte> buf, ReadOnlySpan<byte> fingerprint) =>
        buf.Length == Size && buf[0] == Magic && buf[1] == Version && buf[2] == KindRequest
        && buf.Slice(4, 4).SequenceEqual(fingerprint[..4]);
}

/// <summary>
/// The PC's pairing code, kept on disk so a phone that paired once can
/// reconnect after the PC app (or the PC) restarts — even if the PC's
/// address changed, via <see cref="Discovery"/>.
///
/// Discovery broadcasts 32 bits of the code's hash, so the code must be long
/// enough that guessing it offline is hopeless and the candidates left over are
/// far too many to try against the PC. 16 hex digits is 64 bits.
/// </summary>
public static class PairingCode
{
    public const int Length = 16;

    private static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PocketPad", "pairing-code.txt");

    public static string Generate() => RandomNumberGenerator.GetHexString(Length, lowercase: true);

    /// <summary>A code as typed by hand: spaces, dashes and capitals do not matter.</summary>
    public static string Normalize(string? typed) =>
        new string((typed ?? "").Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

    /// <summary>Blocks of four, easier to read off the screen and type.</summary>
    public static string Grouped(string code) =>
        string.Join(" ", code.Chunk(4).Select(c => new string(c)));

    /// <summary>
    /// The saved code, or a new one. The 8-digit codes of earlier versions are
    /// replaced: they can be worked out from a phone's discovery broadcast, so
    /// a phone paired with one has to pair again.
    /// </summary>
    public static string LoadOrCreate(string? path = null)
    {
        try
        {
            var existing = File.ReadAllText(path ?? DefaultPath).Trim();
            if (existing.Length == Length && existing.All(Uri.IsHexDigit)) return existing.ToLowerInvariant();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var code = Generate();
        TrySave(code, path); // if it fails the code is still usable for this launch
        return code;
    }

    /// <summary>Remember <paramref name="code"/> for later launches; false if it could not be written.</summary>
    public static bool TrySave(string code, string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, code);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
