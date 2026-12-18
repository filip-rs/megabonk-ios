using System.Text;
using Bonk.Assets;
using Xunit;

namespace Bonk.Tests;

public class AddressablesCatalogTests
{
    private static byte[] JsonObject(string json)
    {
        var asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
        var cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
        var body = Encoding.Unicode.GetBytes(json);
        return [7, (byte)asm.Length, .. asm, (byte)cls.Length, .. cls, .. BitConverter.GetBytes(body.Length), .. body];
    }

    [Fact]
    public void ClearsCrcsKeepingLength()
    {
        byte[] data = [.. JsonObject("{\"m_Hash\":\"ab\",\"m_Crc\":3523527737,\"m_Timeout\":0}"),
                       .. JsonObject("{\"m_Crc\":0,\"x\":1}"),
                       .. JsonObject("{\"m_Crc\":7}")];
        int length = data.Length;
        Assert.Equal(2, AddressablesCatalog.ClearCrcs(data));
        Assert.Equal(length, data.Length);
        var text = Encoding.Unicode.GetString(data);
        Assert.Contains("\"m_Crc\":0         ,\"m_Timeout\":0}", text);
        Assert.Contains("{\"m_Crc\":0,\"x\":1}", text);
        Assert.Contains("{\"m_Crc\":0}", text);
        Assert.DoesNotContain("3523527737", text);
    }

    [Fact]
    public void RewritesCatalogFile()
    {
        var extra = Convert.ToBase64String(JsonObject("{\"m_Crc\":1559503423,\"m_BundleSize\":3499}"));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, $"{{\"m_LocatorId\":\"A\",\"m_ExtraDataString\":\"{extra}\",\"m_resourceTypes\":[]}}");
            Assert.Equal(1, AddressablesCatalog.ClearBundleCrcs(path));
            var after = File.ReadAllText(path);
            Assert.StartsWith("{\"m_LocatorId\":\"A\",\"m_ExtraDataString\":\"", after);
            var start = after.IndexOf("String\":\"", StringComparison.Ordinal) + 9;
            var decoded = Encoding.Unicode.GetString(Convert.FromBase64String(after[start..after.IndexOf('"', start)]));
            Assert.Contains("\"m_Crc\":0         ,\"m_BundleSize\":3499", decoded);
            Assert.Equal(0, AddressablesCatalog.ClearBundleCrcs(path));
        }
        finally { File.Delete(path); }
    }
}
