using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rpg.Hosting.Facts;

namespace Rpg.Hosting.Lake;

/// <summary>
/// One Kafka record from the lake (spec data-lake DL4): line i of a values file and of its keys and headers siblings, at the
/// file's start offset + i. Value is the produced bytes, untouched.
/// </summary>
public sealed record LakeRecord(string Topic, int Partition, long Offset, string? Key, byte[] Value, IReadOnlyList<LakeHeader> Headers)
{
    /// <summary>The message the live consumer would have received (DL9). <paramref name="name"/> is the topic's unprefixed name.</summary>
    public FactMessage ToFactMessage(string name, string? topicId) => new(Topic, name, Partition, Offset,
        Key is null ? null : Encoding.UTF8.GetBytes(Key), Value,
        Headers.Select(h => new KeyValuePair<string, byte[]>(h.Key, Encoding.UTF8.GetBytes(h.Value ?? ""))).ToList())
    {
        TopicId = topicId,
    };
}

public sealed record LakeHeader(string Key, string? Value);

/// <summary>A values file's identity, parsed from its name (DL5): which records it may hold, and its two siblings.</summary>
public sealed partial record LakeObject(string Directory, string Topic, DateOnly Date, int Partition, long StartOffset, string ValuesName,
    string KeysName, string HeadersName)
{
    private const string ValuesExtension = ".jsonl.gz";
    private const string KeysExtension = ".keys.json.gz";
    private const string HeadersExtension = ".headers.json.gz";

    /// <summary>When the store last wrote the values file (a listing's; not part of the name).</summary>
    public DateTimeOffset LastModified { get; init; }

    /// <summary>The object a values file's name describes; null for any other name (a keys or headers sibling, a foreign file).</summary>
    public static LakeObject? Parse(string name)
    {
        var match = ValuesPattern().Match(name);
        if (!match.Success
            || !DateOnly.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || !int.TryParse(match.Groups["partition"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var partition)
            || !long.TryParse(match.Groups["offset"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
        {
            return null;
        }

        var stem = name[..^ValuesExtension.Length];
        return new LakeObject(match.Groups["directory"].Value, match.Groups["topic"].Value, date, partition, offset, name,
            stem + KeysExtension, stem + HeadersExtension);
    }

    /// <summary>True for a name the sink writes beside a values file.</summary>
    public static bool IsSibling(string name) =>
        name.EndsWith(KeysExtension, StringComparison.Ordinal) || name.EndsWith(HeadersExtension, StringComparison.Ordinal);

    [GeneratedRegex(@"^(?<directory>[^/]+)/(?<topic>[^/]+)/date=(?<date>\d{4}-\d{2}-\d{2})/\k<topic>\+(?<partition>\d+)\+(?<offset>\d{10,})\.jsonl\.gz$")]
    private static partial Regex ValuesPattern();
}

/// <summary>The three files of one flush, unzipped, as records (DL4).</summary>
public static class LakeLines
{
    /// <summary>
    /// Null with <paramref name="problem"/> when the files do not belong together (another line count: a flush cut short, F4b) or a
    /// key or header line cannot be read.
    /// </summary>
    public static IReadOnlyList<LakeRecord>? Parse(LakeObject file, byte[] values, byte[] keys, byte[] headers, out string? problem)
    {
        var valueLines = Split(values);
        var keyLines = Split(keys);
        var headerLines = Split(headers);
        if (valueLines.Count != keyLines.Count || valueLines.Count != headerLines.Count)
        {
            problem = $"{file.ValuesName} has {valueLines.Count} records, its keys file {keyLines.Count} and its headers file {headerLines.Count}";
            return null;
        }

        problem = null;
        var records = new List<LakeRecord>(valueLines.Count);
        for (var i = 0; i < valueLines.Count; i++)
        {
            try
            {
                records.Add(new LakeRecord(file.Topic, file.Partition, file.StartOffset + i,
                    JsonSerializer.Deserialize<string?>(keyLines[i].Span), valueLines[i].ToArray(), ParseHeaders(headerLines[i])));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                problem = $"{file.ValuesName}: the key or headers of offset {file.StartOffset + i} cannot be read ({e.Message})";
                return null;
            }
        }

        return records;
    }

    private static List<LakeHeader> ParseHeaders(ReadOnlyMemory<byte> line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("headers").EnumerateArray()
            .Select(h => new LakeHeader(h.GetProperty("key").GetString() ?? "", h.GetProperty("value").GetString())).ToList();
    }

    /// <summary>The lines without their line feeds; the sink ends every record with one, so nothing follows the last.</summary>
    private static List<ReadOnlyMemory<byte>> Split(byte[] bytes)
    {
        var lines = new List<ReadOnlyMemory<byte>>();
        ReadOnlyMemory<byte> rest = bytes;
        while (!rest.IsEmpty)
        {
            var end = rest.Span.IndexOf((byte)'\n');
            if (end < 0)
            {
                lines.Add(rest);
                break;
            }

            lines.Add(rest[..end]);
            rest = rest[(end + 1)..];
        }

        return lines;
    }
}
