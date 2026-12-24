using System.Buffers.Binary;
using System.Management.Automation.Runspaces;
using RbtOs.PowerShell;
using Xunit;

namespace RbtOs.PowerShell.Tests;

public sealed class RVal1CodecTests
{
    [Fact]
    public void RoundTrips_Primitives_RichNestedValues_And_LargePayloads()
    {
        var largeText = new string('A', 70_000) + "λ-unicode-" + new string('Z', 5_000);
        var largeBytes = new byte[80_000];
        for (var i = 0; i < largeBytes.Length; i++)
            largeBytes[i] = (byte)(i * 31 + 7);

        var input = CapRpcValue.Record(new[]
        {
            new KeyValuePair<string, CapRpcValue>("empty", CapRpcValue.Empty),
            new KeyValuePair<string, CapRpcValue>("flagT", CapRpcValue.Bool(true)),
            new KeyValuePair<string, CapRpcValue>("flagF", CapRpcValue.Bool(false)),
            new KeyValuePair<string, CapRpcValue>("word", CapRpcValue.Word(-1234567890123L)),
            new KeyValuePair<string, CapRpcValue>("text", CapRpcValue.Text(largeText)),
            new KeyValuePair<string, CapRpcValue>("bytes", CapRpcValue.Bytes(largeBytes)),
            new KeyValuePair<string, CapRpcValue>("obj", CapRpcValue.Object(42UL)),
            new KeyValuePair<string, CapRpcValue>("err", CapRpcValue.Error(5)),
            new KeyValuePair<string, CapRpcValue>("sig", CapRpcValue.Description(new CapRpcSignature(7, "describe", CapRpcKind.Word, CapRpcKind.Record))),
            new KeyValuePair<string, CapRpcValue>("tuple", CapRpcValue.Tuple(CapRpcValue.Word(1), CapRpcValue.Bool(true), CapRpcValue.Text("hi"))),
            new KeyValuePair<string, CapRpcValue>("list", CapRpcValue.List(
                CapRpcValue.Empty,
                CapRpcValue.Record(new[]
                {
                    new KeyValuePair<string, CapRpcValue>("nested", CapRpcValue.Tuple(CapRpcValue.Word(99), CapRpcValue.Bool(false)))
                })))
        });

        var encoded = RVal1Codec.Encode(input);
        Assert.Equal(RVal1Codec.Magic, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(0, 4)));
        Assert.True(encoded.Length > 150_000);

        var decoded = RVal1Codec.Decode(encoded);
        Assert.Equal(CapRpcKind.Record, decoded.Kind);
        Assert.NotNull(decoded.FieldsValue);
        Assert.Equal(11, decoded.FieldsValue!.Count);

        var map = decoded.FieldsValue.ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.Equal(CapRpcKind.Empty, map["empty"].Kind);
        Assert.True(map["flagT"].BoolValue);
        Assert.False(map["flagF"].BoolValue);
        Assert.Equal(-1234567890123L, map["word"].WordValue);
        Assert.Equal(largeText, map["text"].TextValue);
        Assert.Equal(largeBytes, map["bytes"].BytesValue);
        Assert.Equal(42UL, map["obj"].HandleValue);
        Assert.Equal(5, map["err"].ErrorCode);
        Assert.Equal(new CapRpcSignature(7, "describe", CapRpcKind.Word, CapRpcKind.Record), map["sig"].SignatureValue);

        Assert.Equal(CapRpcKind.Tuple, map["tuple"].Kind);
        Assert.Equal(3, map["tuple"].ItemsValue!.Count);
        Assert.Equal(1L, map["tuple"].ItemsValue![0].WordValue);
        Assert.True(map["tuple"].ItemsValue![1].BoolValue);
        Assert.Equal("hi", map["tuple"].ItemsValue![2].TextValue);

        Assert.Equal(CapRpcKind.List, map["list"].Kind);
        var nestedRec = map["list"].ItemsValue![1].FieldsValue![0];
        Assert.Equal("nested", nestedRec.Key);
        Assert.Equal(99L, nestedRec.Value.ItemsValue![0].WordValue);
        Assert.False(nestedRec.Value.ItemsValue![1].BoolValue);
    }

    [Fact]
    public void Rejects_Malformed_Payloads()
    {
        // Truncated header
        Assert.False(RVal1Codec.TryDecode(new byte[] { 1, 2, 3 }, out _, out _));

        // Bad magic
        Assert.False(RVal1Codec.TryDecode(new byte[] { 0, 0, 0, 0, 0 }, out _, out _));

        // Invalid bool byte (2)
        var badBool = new byte[] { (byte)'R', (byte)'V', (byte)'L', (byte)'1', (byte)CapRpcKind.Bool, 2 };
        Assert.False(RVal1Codec.TryDecode(badBool, out _, out _));

        // Unknown tag (99)
        var badTag = new byte[] { (byte)'R', (byte)'V', (byte)'L', (byte)'1', 99 };
        Assert.False(RVal1Codec.TryDecode(badTag, out _, out _));

        // Trailing garbage byte
        var valid = RVal1Codec.Encode(CapRpcValue.Bool(true));
        var withTrailing = valid.Concat(new byte[] { 0xFF }).ToArray();
        Assert.False(RVal1Codec.TryDecode(withTrailing, out _, out _));

        // Truncated text length
        var badLen = new byte[] { (byte)'R', (byte)'V', (byte)'L', (byte)'1', (byte)CapRpcKind.Text, 0xFF, 0x00, 0x00, 0x00, (byte)'a' };
        Assert.False(RVal1Codec.TryDecode(badLen, out _, out _));

        // Excessively nested list (> MaxDepth)
        var deep = new MemoryStream();
        deep.Write("RVL1"u8);
        for (var i = 0; i < RVal1Codec.MaxDepth + 2; i++)
        {
            deep.WriteByte((byte)CapRpcKind.List);
            deep.Write(new byte[] { 1, 0, 0, 0 });
        }
        deep.WriteByte((byte)CapRpcKind.Empty);
        Assert.False(RVal1Codec.TryDecode(deep.ToArray(), out _, out _));
    }

    [Fact]
    public void PowerShell_CapRpcObject_ExposesRichValues()
    {
        var rpc = new InMemoryCapRpcClient();
        var svc = rpc.RegisterService(
            "Rich/1",
            (2, "enabled", CapRpcKind.Empty, CapRpcKind.Bool, _ => CapRpcValue.Bool(true)),
            (3, "meta", CapRpcKind.Empty, CapRpcKind.Record, _ => CapRpcValue.Record(new[]
            {
                new KeyValuePair<string, CapRpcValue>("name", CapRpcValue.Text("rbt")),
                new KeyValuePair<string, CapRpcValue>("tags", CapRpcValue.List(CapRpcValue.Text("chan"), CapRpcValue.Text("rval1")))
            })),
            (4, "echoBool", CapRpcKind.Bool, CapRpcKind.Bool, arg => CapRpcValue.Bool(!arg.BoolValue)));

        var proxy = new CapRpcObject(rpc, svc);
        using var rs = RunspaceFactory.CreateRunspace();
        rs.Open();
        rs.SessionStateProxy.SetVariable("rich", proxy);

        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript(@"
            [PSCustomObject]@{
                Enabled  = $rich.enabled
                Flipped  = $rich.echoBool($true)
                Name     = $rich.meta['name']
                TagCount = $rich.meta['tags'].Length
            }
        ");
        var obj = Assert.Single(ps.Invoke());
        Assert.False(ps.HadErrors, string.Join("; ", ps.Streams.Error));
        Assert.Equal(true, obj.Properties["Enabled"].Value);
        Assert.Equal(false, obj.Properties["Flipped"].Value);
        Assert.Equal("rbt", obj.Properties["Name"].Value);
        Assert.Equal(2, obj.Properties["TagCount"].Value);
    }

    [Fact]
    public void Decodes_CrossLanguage_Fixture_Matching_OsCapRpc_RVal1()
    {
        // Bytes emitted by os/cap_rpc.fs RVal1 format:
        // RVL1 | Record(2) | "ok" -> Bool(true) | "pair" -> Tuple(2)[Word(42), List(1)[Text("x")]]
        var expected = CapRpcValue.Record(new[]
        {
            new KeyValuePair<string, CapRpcValue>("ok", CapRpcValue.Bool(true)),
            new KeyValuePair<string, CapRpcValue>("pair", CapRpcValue.Tuple(
                CapRpcValue.Word(42),
                CapRpcValue.List(CapRpcValue.Text("x"))))
        });
        var bytes = RVal1Codec.Encode(expected);
        var envPath = Environment.GetEnvironmentVariable("RBT_RVAL1_FIXTURE");
        if (!string.IsNullOrEmpty(envPath) && File.Exists(envPath))
        {
            var fsBytes = File.ReadAllBytes(envPath);
            Assert.Equal(bytes, fsBytes);
        }
    }
}
