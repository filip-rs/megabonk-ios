using System.Text;
using AssetsTools.NET;

namespace Bonk.Assets;

/// <summary>Text dump of a deserialized object, with long arrays and byte blobs summarized.</summary>
public static class FieldDump
{
    public static string Dump(AssetTypeValueField root, int maxArray = 8, int maxDepth = 64)
    {
        var sb = new StringBuilder();
        Write(sb, root, 0, maxArray, maxDepth);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, AssetTypeValueField f, int depth, int maxArray, int maxDepth)
    {
        if (depth > maxDepth) return;
        sb.Append(' ', depth * 2).Append(f.TypeName).Append(' ').Append(f.FieldName);
        var v = f.Value;
        if (v is not null)
        {
            switch (v.ValueType)
            {
                case AssetValueType.String:
                    var s = f.AsString;
                    sb.Append(" = \"").Append(s.Length > 120 ? s[..120] + "…" : s).Append('"');
                    break;
                case AssetValueType.ByteArray:
                    var b = f.AsByteArray;
                    sb.Append($" = byte[{b.Length}] {Convert.ToHexString(b.AsSpan(0, Math.Min(16, b.Length)))}");
                    break;
                case AssetValueType.Array:
                    sb.Append($" [{f.Children.Count}]");
                    break;
                default:
                    sb.Append(" = ").Append(v.AsObject);
                    break;
            }
        }
        sb.Append('\n');
        int shown = 0;
        foreach (var c in f.Children)
        {
            if (v?.ValueType == AssetValueType.Array && shown++ >= maxArray)
            {
                sb.Append(' ', (depth + 1) * 2).Append($"… {f.Children.Count - maxArray} more\n");
                break;
            }
            Write(sb, c, depth + 1, maxArray, maxDepth);
        }
    }
}
