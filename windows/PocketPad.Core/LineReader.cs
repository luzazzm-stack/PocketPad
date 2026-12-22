using System.Text;

namespace PocketPad.Core;

/// <summary>
/// Reads '\n'-terminated UTF-8 lines with a hard cap on their length. A plain
/// StreamReader grows its string for as long as the peer withholds the newline,
/// and this is read before the peer has proved anything.
/// </summary>
internal sealed class LineReader(Stream stream, int maxBytes)
{
    private readonly byte[] _buffer = new byte[maxBytes];
    private int _length;

    /// <summary>The next line without its newline, or null at end of stream.</summary>
    /// <exception cref="InvalidDataException">The line is longer than the cap.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        while (true)
        {
            int end = Array.IndexOf(_buffer, (byte)'\n', 0, _length);
            if (end >= 0)
            {
                var line = Encoding.UTF8.GetString(_buffer, 0, end);
                _length -= end + 1;
                Buffer.BlockCopy(_buffer, end + 1, _buffer, 0, _length);
                return line;
            }
            if (_length == _buffer.Length)
                throw new InvalidDataException("control line too long");
            int read = await stream.ReadAsync(_buffer.AsMemory(_length), ct).ConfigureAwait(false);
            if (read == 0)
                return null;
            _length += read;
        }
    }
}
