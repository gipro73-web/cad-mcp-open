using System.Text;
using System.Text.Json.Nodes;

namespace CadMcp.Host.Core;

/// <summary>
/// Exact name resolution with diagnostics only. A candidate is accepted only on ordinal equality.
/// Case/alphabet look-alikes (Latin "B25" vs Cyrillic "В25") are reported, never used.
/// </summary>
public static class NameMatch
{
    // Latin letters visually identical to Cyrillic ones (diagnostic normalisation only).
    private static readonly Dictionary<char, char> LatinToCyrillic = new()
    {
        ['A'] = 'А', ['B'] = 'В', ['C'] = 'С', ['E'] = 'Е', ['H'] = 'Н', ['K'] = 'К', ['M'] = 'М',
        ['O'] = 'О', ['P'] = 'Р', ['T'] = 'Т', ['X'] = 'Х', ['Y'] = 'У',
        ['a'] = 'а', ['c'] = 'с', ['e'] = 'е', ['o'] = 'о', ['p'] = 'р', ['x'] = 'х', ['y'] = 'у',
    };

    public static string Skeleton(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormC))
            sb.Append(LatinToCyrillic.TryGetValue(ch, out var c) ? c : ch);
        return sb.ToString().ToUpperInvariant().Replace('Ё', 'Е');
    }

    /// <summary>Resolve exactly one candidate whose key equals <paramref name="wanted"/> ordinally.</summary>
    public static T ResolveExact<T>(IEnumerable<T> candidates, Func<T, string> key, string wanted, string what)
    {
        if (string.IsNullOrEmpty(wanted))
            throw new HostError(ErrorCodes.BadRequest, $"{what}: an exact name is required (no default is applied).");
        var all = candidates.ToList();
        var exact = all.Where(c => string.Equals(key(c), wanted, StringComparison.Ordinal)).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1)
            throw new HostError(ErrorCodes.Ambiguous, $"{what} '{wanted}' matches {exact.Count} elements; specify a narrower key.",
                new JsonObject { ["count"] = exact.Count });
        var sk = Skeleton(wanted);
        var look = all.Select(key).Where(k => Skeleton(k) == sk).Distinct().Take(5).ToList();
        if (look.Count > 0)
            throw new HostError(ErrorCodes.AlphabetMismatch,
                $"{what} '{wanted}' not found exactly; differs from existing name(s) only by case/alphabet. Nothing was substituted.",
                new JsonObject { ["look_alikes"] = new JsonArray(look.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()) });
        throw new HostError(ErrorCodes.NotFound, $"{what} '{wanted}' not found. Nothing was substituted.");
    }
}
