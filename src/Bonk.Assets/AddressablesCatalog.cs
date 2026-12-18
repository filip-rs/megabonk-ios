using System.Text;
using System.Text.Json.Nodes;

namespace Bonk.Assets;

/// <summary>
/// Edits an Addressables 1.x content catalog (<c>catalog.json</c>).
///
/// Each asset bundle location carries <c>AssetBundleRequestOptions</c> with the CRC of the bundle as it was built.
/// Unity refuses to load a local bundle whose data doesn't match ("CRC Mismatch ... Will not load AssetBundle"), and
/// retargeting rewrites every bundle, so the CRCs have to go. A CRC of 0 means "don't check".
///
/// The options live in <c>m_ExtraDataString</c>: base64 of a byte array of serialized objects
/// (<c>SerializationUtilities.WriteObjectToByteList</c>). A JSON object is
/// <c>u8 7, u8 len, assembly name, u8 len, class name, i32 byteLength, UTF-16LE JSON</c>, and catalog entries refer
/// to objects by byte offset, so every edit keeps the length: the digits become <c>0</c> padded with spaces.
/// </summary>
public static class AddressablesCatalog
{
    /// <summary>Sets every bundle CRC in the catalog to 0. Returns how many were changed.</summary>
    public static int ClearBundleCrcs(string catalogPath)
    {
        var text = File.ReadAllText(catalogPath);
        var root = JsonNode.Parse(text)?.AsObject()
            ?? throw new InvalidDataException($"{catalogPath}: not a JSON object");
        if (root["m_ExtraDataString"]?.GetValue<string>() is not { } extra) return 0;
        var data = Convert.FromBase64String(extra);
        int changed = ClearCrcs(data);
        if (changed == 0) return 0;
        // Swap the base64 text in place (same length, same alphabet) rather than re-serializing the whole catalog.
        int at = text.IndexOf("\"" + extra + "\"", StringComparison.Ordinal);
        if (at < 0 || text.IndexOf("\"" + extra + "\"", at + 1, StringComparison.Ordinal) >= 0)
            throw new InvalidDataException($"{catalogPath}: m_ExtraDataString is escaped or not unique");
        File.WriteAllText(catalogPath, string.Concat(text.AsSpan(0, at + 1), Convert.ToBase64String(data), text.AsSpan(at + 1 + extra.Length)));
        return changed;
    }

    /// <summary>Rewrites <c>"m_Crc":&lt;digits&gt;</c> in the UTF-16 JSON objects in place.</summary>
    public static int ClearCrcs(byte[] data)
    {
        var key = Encoding.Unicode.GetBytes("\"m_Crc\":");
        int changed = 0;
        for (int at = data.AsSpan().IndexOf(key); at >= 0;)
        {
            int p = at + key.Length;
            int digits = 0;
            while (p + 2 * digits + 1 < data.Length && data[p + 2 * digits + 1] == 0 &&
                   data[p + 2 * digits] is >= (byte)'0' and <= (byte)'9') digits++;
            if (digits > 0 && !(digits == 1 && data[p] == '0'))
            {
                data[p] = (byte)'0';
                for (int i = 1; i < digits; i++) data[p + 2 * i] = (byte)' ';
                changed++;
            }
            int next = data.AsSpan(p).IndexOf(key);
            at = next < 0 ? -1 : p + next;
        }
        return changed;
    }
}
