using System.Text;

namespace Cshubben.Core.Features.ChangeMap;

/// <summary>One answer of <c>git cat-file --batch</c>: the object's text, or null when git said "missing".</summary>
public sealed record GitBlob(string Request, string? Text);

/// <summary>
/// Reads the output of <c>git cat-file --batch</c>. Each object is framed by its size in <b>bytes</b> ("&lt;sha&gt; &lt;type&gt; &lt;size&gt;\n",
/// then exactly that many bytes, then "\n"), so the output must be read as bytes; decoding it as text first would shift every frame after
/// the first non-ASCII character. Each blob is decoded as UTF-8 on its own.
/// </summary>
public static class GitBatchReader
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>Parses the answers to <paramref name="requests"/>, in the same order.</summary>
    public static IReadOnlyList<GitBlob> Parse(ReadOnlySpan<byte> output, IReadOnlyList<string> requests)
    {
        var result = new List<GitBlob>(requests.Count);
        var position = 0;
        foreach (var request in requests)
        {
            var newline = output[position..].IndexOf((byte)'\n');
            if (newline < 0) throw new FormatException("git cat-file output ended early, before the answer to " + request);
            var header = Encoding.ASCII.GetString(output.Slice(position, newline));
            position += newline + 1;

            if (header.EndsWith(" missing", StringComparison.Ordinal) || header.EndsWith(" ambiguous", StringComparison.Ordinal))
            {
                result.Add(new GitBlob(request, null));
                continue;
            }

            var parts = header.Split(' ');
            if (parts.Length != 3 || !int.TryParse(parts[2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var size))
                throw new FormatException("Unexpected git cat-file header: " + header);
            if (position + size > output.Length) throw new FormatException("git cat-file output is shorter than the size it announced for " + request);

            var body = output.Slice(position, size);
            if (body.Length >= 3 && body[0] == 0xEF && body[1] == 0xBB && body[2] == 0xBF) body = body[3..];
            result.Add(new GitBlob(request, parts[1] == "blob" ? Utf8.GetString(body) : null));
            position += size;
            if (position < output.Length && output[position] == (byte)'\n') position++;
        }

        return result;
    }
}
