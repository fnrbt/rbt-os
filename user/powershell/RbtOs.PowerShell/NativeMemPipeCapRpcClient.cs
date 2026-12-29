using System.Runtime.InteropServices;
using System.Text;

namespace RbtOs.PowerShell;

/// <summary>
/// Native ring-3 <see cref="ICapRpcClient"/> multiplexed over the unified <c>OsChan</c>
/// (<c>CHN1</c>) channel via <c>rbt_caprpc_call</c> in <c>rbt_avalonia_shim</c>.
/// Talks directly to <c>DesktopHome</c>'s live <c>Environment/1</c> capability tree
/// (<c>apps</c>, <c>clock</c>, <c>fonts</c>, <c>linux</c>).
/// </summary>
public sealed class NativeMemPipeCapRpcClient : ICapRpcClient
{
    private const string ShimLib = "rbt_avalonia_shim";
    private const int InitialOutBufferBytes = 65536;
    private const int MaxBodyBytes = RVal1Codec.MaxBytes;
    private const int MaxDescribeMembers = 65536;

    [DllImport(ShimLib, EntryPoint = "rbt_caprpc_call", ExactSpelling = true)]
    private static extern unsafe int NativeCapRpcCall(
        uint handle,
        int methodId,
        uint argKind,
        long argWord,
        byte* argBuf,
        uint argLen,
        out uint outResKind,
        out long outResWord,
        byte* outBuf,
        uint outCap,
        out uint outLen);

    [DllImport(ShimLib, EntryPoint = "rbt_caprpc_read_resp", ExactSpelling = true)]
    private static extern unsafe int NativeCapRpcReadResp(
        uint offset,
        byte* outBuf,
        uint outCap);

    /// <summary>
    /// Returns <see langword="true"/> when running inside rbt-os CoreCLR with a live
    /// ring-0 <c>Environment/1</c> <c>CapRpc</c> root attached to handle 0.
    /// </summary>
    public static bool TryProbe()
    {
        try
        {
            var probe = new NativeMemPipeCapRpcClient();
            return string.Equals(probe.DescribeInterface(0UL), "Environment/1", StringComparison.Ordinal);
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Returns a live <see cref="NativeMemPipeCapRpcClient"/> on rbt-os, or a seeded
    /// in-memory <c>Environment/1</c> fallback when running on a dev host.
    /// </summary>
    public static ICapRpcClient CreateOrFallback() =>
        TryProbe() ? new NativeMemPipeCapRpcClient() : CreateFallbackEnvironment();

    public static InMemoryCapRpcClient CreateFallbackEnvironment()
    {
        var rpc = new InMemoryCapRpcClient();
        var startTick = Environment.TickCount64;
        var appsHandle = rpc.RegisterService(
            "AppManager/1",
            (2, "list", CapRpcKind.Empty, CapRpcKind.Text, _ =>
                CapRpcValue.Text("browser\tBrowser\tWeb\t800x590\nmachines\tMachines\tMachines\t940x620\ndotnet-app\tIseberg\t.NET\t960x640")),
            (3, "count", CapRpcKind.Empty, CapRpcKind.Word, _ => CapRpcValue.Word(3L)),
            (4, "activate", CapRpcKind.Text, CapRpcKind.Text, arg =>
                CapRpcValue.Text($"activated:{arg.TextValue ?? string.Empty}")));

        var clockHandle = rpc.RegisterService(
            "Clock/1",
            (2, "uptimeMs", CapRpcKind.Empty, CapRpcKind.Word, _ => CapRpcValue.Word(Environment.TickCount64 - startTick)),
            (3, "wallMs", CapRpcKind.Empty, CapRpcKind.Word, _ => CapRpcValue.Word(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));

        var fontsHandle = rpc.RegisterService(
            "Fonts/1",
            (2, "default", CapRpcKind.Empty, CapRpcKind.Word, _ => CapRpcValue.Word(1L)),
            (3, "match", CapRpcKind.Text, CapRpcKind.Text, arg =>
                CapRpcValue.Text($"1\tLiberation Mono\t400\t{arg.TextValue ?? "default"}")),
            (4, "list", CapRpcKind.Empty, CapRpcKind.Text, _ =>
                CapRpcValue.Text("1\tNoto Sans\t400\n2\tLiberation Mono\t400\n3\tLucida\t700")));

        var comps = new List<string>
        {
            "dev-work\tpersistent\trunning",
            "scratch-browse\tephemeral\tstopped"
        };
        var linuxHandle = rpc.RegisterService(
            "LinuxRun/1",
            (2, "list", CapRpcKind.Empty, CapRpcKind.Text, _ => CapRpcValue.Text(string.Join("\n", comps))),
            (4, "create_ephemeral", CapRpcKind.Text, CapRpcKind.Text, arg =>
            {
                var id = (arg.TextValue ?? "ephem").Split('\t')[0];
                var line = $"{id}\tephemeral\tstopped";
                comps.Add(line);
                return CapRpcValue.Text(line);
            }));

        var names = new[] { "apps", "clock", "fonts", "linux" };
        var map = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase)
        {
            ["apps"] = appsHandle,
            ["clock"] = clockHandle,
            ["fonts"] = fontsHandle,
            ["linux"] = linuxHandle
        };

        var rootHandle = rpc.RegisterService(
            "Environment/1",
            (2, "service", CapRpcKind.Word, CapRpcKind.Text, arg =>
                arg.WordValue >= 0 && arg.WordValue < names.Length
                    ? CapRpcValue.Text(names[arg.WordValue])
                    : CapRpcValue.Error(2)),
            (3, "resolve", CapRpcKind.Text, CapRpcKind.Object, arg =>
                arg.TextValue is not null && map.TryGetValue(arg.TextValue, out var h)
                    ? CapRpcValue.Object(h)
                    : CapRpcValue.Error(2)));

        if (rootHandle != 0UL)
        {
            // Keep caller handle explicit; tests typically pass rootHandle, while native uses 0.
        }
        return rpc;
    }

    public string DescribeInterface(ulong handle)
    {
        var reply = Invoke(handle, 0, CapRpcValue.Word(-1L));
        if (reply.Kind == CapRpcKind.Text && reply.TextValue is not null)
            return reply.TextValue;
        throw new InvalidOperationException($"CapRpc describe(-1) failed for handle {handle} (kind={reply.Kind}, err={reply.ErrorCode}).");
    }

    public IReadOnlyList<CapRpcSignature> DescribeMembers(ulong handle)
    {
        var members = new List<CapRpcSignature>();
        for (var i = 0; i < MaxDescribeMembers; i++)
        {
            var reply = Invoke(handle, 0, CapRpcValue.Word(i));
            if (reply.Kind == CapRpcKind.Description && reply.SignatureValue.HasValue)
            {
                members.Add(reply.SignatureValue.Value);
                continue;
            }
            break;
        }
        return members;
    }

    public CapRpcSignature? Lookup(ulong handle, string memberName)
    {
        foreach (var sig in DescribeMembers(handle))
        {
            if (string.Equals(sig.Name, memberName, StringComparison.OrdinalIgnoreCase))
                return sig;
        }
        return null;
    }

    public unsafe CapRpcValue Invoke(ulong handle, int methodId, CapRpcValue argument)
    {
        var argKind = (uint)argument.Kind;
        long argWord = 0;
        byte[] argBytes = Array.Empty<byte>();

        switch (argument.Kind)
        {
            case CapRpcKind.Empty:
                break;
            case CapRpcKind.Word:
                argWord = argument.WordValue;
                break;
            case CapRpcKind.Text:
                argBytes = Encoding.UTF8.GetBytes(argument.TextValue ?? string.Empty);
                break;
            case CapRpcKind.Bytes:
                argBytes = argument.BytesValue ?? Array.Empty<byte>();
                break;
            case CapRpcKind.Bool:
                argWord = argument.BoolValue ? 1L : 0L;
                break;
            case CapRpcKind.Tuple:
            case CapRpcKind.List:
            case CapRpcKind.Record:
                argBytes = RVal1Codec.Encode(argument);
                break;
            default:
                throw new InvalidOperationException($"Unsupported CapRpc argument kind: {argument.Kind}");
        }

        if (argBytes.Length > MaxBodyBytes)
            throw new InvalidOperationException($"CapRpc argument exceeds {MaxBodyBytes} bytes.");

        var outBuf = new byte[InitialOutBufferBytes];
        uint resKind;
        long resWord;
        uint outLen;
        int rc;

        fixed (byte* pArg = argBytes)
        fixed (byte* pOut = outBuf)
        {
            rc = NativeCapRpcCall(
                (uint)handle,
                methodId,
                argKind,
                argWord,
                argBytes.Length == 0 ? null : pArg,
                (uint)argBytes.Length,
                out resKind,
                out resWord,
                pOut,
                (uint)outBuf.Length,
                out outLen);
        }

        if (rc != 0)
            throw new InvalidOperationException($"rbt_caprpc_call failed (rc={rc}, handle={handle}, method={methodId}).");

        var fullLen = (int)Math.Min(outLen, (uint)MaxBodyBytes);
        byte[] payload;
        if (fullLen <= outBuf.Length)
        {
            payload = outBuf;
        }
        else
        {
            payload = new byte[fullLen];
            Array.Copy(outBuf, 0, payload, 0, outBuf.Length);
            var offset = outBuf.Length;
            while (offset < fullLen)
            {
                var want = fullLen - offset;
                int got;
                fixed (byte* pDst = &payload[offset])
                {
                    got = NativeCapRpcReadResp((uint)offset, pDst, (uint)want);
                }
                if (got <= 0)
                    break;
                offset += got;
            }
            fullLen = offset;
        }

        return (CapRpcKind)resKind switch
        {
            CapRpcKind.Empty => CapRpcValue.Empty,
            CapRpcKind.Word => CapRpcValue.Word(resWord),
            CapRpcKind.Text => CapRpcValue.Text(Encoding.UTF8.GetString(payload, 0, fullLen)),
            CapRpcKind.Bytes => CapRpcValue.Bytes(payload.AsSpan(0, fullLen).ToArray()),
            CapRpcKind.Object => CapRpcValue.Object((ulong)resWord),
            CapRpcKind.Description => CapRpcValue.Description(new CapRpcSignature(
                (int)(resWord & 0xFFFFL),
                Encoding.UTF8.GetString(payload, 0, fullLen),
                (CapRpcKind)((resWord >> 16) & 0xFFL),
                (CapRpcKind)((resWord >> 24) & 0xFFL))),
            CapRpcKind.Error => CapRpcValue.Error((int)resWord),
            CapRpcKind.Bool => CapRpcValue.Bool(resWord != 0),
            CapRpcKind.Tuple or CapRpcKind.List or CapRpcKind.Record =>
                RVal1Codec.Decode(payload.AsSpan(0, fullLen)),
            _ => CapRpcValue.Error(3)
        };
    }
}
