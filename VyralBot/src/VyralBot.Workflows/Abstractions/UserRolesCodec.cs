using System.Text;

namespace VyralBot.Workflows.Abstractions;

/// <summary>
/// Delimiter-safe encoding for the comma-separated "userRoles" variable
/// (issue #127 follow-up to #119).
///
/// Discord role NAMES may contain commas (and backslashes), so a plain
/// <c>string.Join(",")</c> / <c>Split(',')</c> round-trip breaks matching:
/// the exact role never matches, its comma fragments false-positive
/// against fragment-named requirements — including a fragment
/// "moderator" satisfying moderator permission checks. Encoding escapes
/// <c>\</c> as <c>\\</c> and <c>,</c> as <c>\,</c> before joining with a
/// plain comma, so role names without those characters encode
/// byte-for-byte as before (fully backward compatible for plain names),
/// while comma/backslash names round-trip exactly.
///
/// Decoding splits only on UNESCAPED commas and unescapes <c>\,</c> /
/// <c>\\</c>; a backslash before any other character is kept literally,
/// so legacy plain strings (e.g. badge lists "moderator,vip") decode as
/// before. Entries are trimmed and empties dropped, matching the legacy
/// <c>Split(',', TrimEntries | RemoveEmptyEntries)</c> semantics. The one
/// inherently ambiguous legacy case — a raw role name containing the
/// two-character sequences <c>\,</c> or <c>\\</c> — was already
/// unrepresentable/unmatchable under plain joining.
/// </summary>
public static class UserRolesCodec
{
    /// <summary>
    /// Encodes role names into the comma-separated {userRoles} form.
    /// Null/whitespace-only entries are skipped (the legacy join filter);
    /// names are otherwise preserved verbatim apart from escaping.
    /// </summary>
    public static string Encode(IEnumerable<string>? roles)
    {
        if (roles == null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        var first = true;
        foreach (var role in roles)
        {
            if (string.IsNullOrWhiteSpace(role))
            {
                continue;
            }

            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            // Backslash first, so the escape added for commas is not
            // itself re-escaped.
            builder.Append(role.Replace("\\", "\\\\").Replace(",", "\\,"));
        }

        return builder.ToString();
    }

    /// <summary>
    /// Decodes a {userRoles} string back into role names: splits on
    /// unescaped commas, unescapes <c>\,</c> and <c>\\</c>, trims entries
    /// and drops empties. Null/blank input decodes to an empty array.
    /// </summary>
    public static string[] Decode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        var roles = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '\\' && i + 1 < raw.Length && (raw[i + 1] == ',' || raw[i + 1] == '\\'))
            {
                current.Append(raw[i + 1]);
                i++;
            }
            else if (c == ',')
            {
                AddEntry(roles, current);
            }
            else
            {
                current.Append(c);
            }
        }

        AddEntry(roles, current);
        return roles.ToArray();
    }

    /// <summary>True when the decoded list contains <paramref name="role"/> (trimmed, case-insensitive).</summary>
    public static bool ContainsRole(string? raw, string? role)
    {
        var wanted = (role ?? string.Empty).Trim();
        if (wanted.Length == 0)
        {
            return false;
        }

        foreach (var name in Decode(raw))
        {
            if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddEntry(List<string> roles, StringBuilder current)
    {
        var entry = current.ToString().Trim();
        current.Clear();
        if (entry.Length > 0)
        {
            roles.Add(entry);
        }
    }
}
