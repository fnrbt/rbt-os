namespace RbtOs.PowerShell;

/// <summary>
/// Wire value kinds mirroring <c>os/cap_rpc.fs</c>.
/// </summary>
public enum CapRpcKind
{
    Empty = 0,
    Word = 1,
    Text = 2,
    Bytes = 3,
    Object = 4,
    Description = 5,
    Error = 6
}

/// <summary>
/// Described method signature returned by <c>CapRpc.describe</c> (method ID 0).
/// </summary>
public readonly record struct CapRpcSignature(int Id, string Name, CapRpcKind Input, CapRpcKind Output);

/// <summary>
/// Typed value exchanged across <see cref="ICapRpcClient"/>.
/// </summary>
public sealed class CapRpcValue
{
    public CapRpcKind Kind { get; }
    public long WordValue { get; }
    public string? TextValue { get; }
    public byte[]? BytesValue { get; }
    public ulong HandleValue { get; }
    public CapRpcSignature? SignatureValue { get; }
    public int ErrorCode { get; }

    private CapRpcValue(
        CapRpcKind kind,
        long wordValue = 0,
        string? textValue = null,
        byte[]? bytesValue = null,
        ulong handleValue = 0,
        CapRpcSignature? signatureValue = null,
        int errorCode = 0)
    {
        Kind = kind;
        WordValue = wordValue;
        TextValue = textValue;
        BytesValue = bytesValue;
        HandleValue = handleValue;
        SignatureValue = signatureValue;
        ErrorCode = errorCode;
    }

    public static readonly CapRpcValue Empty = new(CapRpcKind.Empty);
    public static CapRpcValue Word(long value) => new(CapRpcKind.Word, wordValue: value);
    public static CapRpcValue Text(string value) => new(CapRpcKind.Text, textValue: value);
    public static CapRpcValue Bytes(byte[] value) => new(CapRpcKind.Bytes, bytesValue: value);
    public static CapRpcValue Object(ulong handle) => new(CapRpcKind.Object, handleValue: handle);
    public static CapRpcValue Description(CapRpcSignature sig) => new(CapRpcKind.Description, signatureValue: sig);
    public static CapRpcValue Error(int code) => new(CapRpcKind.Error, errorCode: code);

    public object? ToClrObject() => Kind switch
    {
        CapRpcKind.Empty => null,
        CapRpcKind.Word => WordValue,
        CapRpcKind.Text => TextValue,
        CapRpcKind.Bytes => BytesValue,
        CapRpcKind.Object => HandleValue,
        CapRpcKind.Description => SignatureValue,
        CapRpcKind.Error => throw new InvalidOperationException($"CapRpc returned error code {ErrorCode}."),
        _ => null
    };

    public static CapRpcValue FromClrObject(object? value) => value switch
    {
        null => Empty,
        CapRpcValue v => v,
        bool b => Word(b ? 1L : 0L),
        byte b => Word(b),
        int i => Word(i),
        long l => Word(l),
        string s => Text(s),
        byte[] bytes => Bytes(bytes),
        _ => Text(value.ToString() ?? string.Empty)
    };
}

/// <summary>
/// Capability RPC transport matching rbt-os <c>CapRpc</c>'s <c>describe</c> / <c>lookup</c> / <c>invoke</c>
/// protocol (method 0 = describe: arg -1 returns interface name, arg >= 0 returns member signature).
/// </summary>
public interface ICapRpcClient
{
    string DescribeInterface(ulong handle);
    IReadOnlyList<CapRpcSignature> DescribeMembers(ulong handle);
    CapRpcSignature? Lookup(ulong handle, string memberName);
    CapRpcValue Invoke(ulong handle, int methodId, CapRpcValue argument);
}

/// <summary>
/// In-memory <see cref="ICapRpcClient"/> hosting local capability objects for tests and prototyping.
/// </summary>
public sealed class InMemoryCapRpcClient : ICapRpcClient
{
    private sealed class ServiceEntry
    {
        public string InterfaceName { get; }
        public List<CapRpcSignature> Signatures { get; } = new();
        public Dictionary<int, Func<CapRpcValue, CapRpcValue>> Handlers { get; } = new();
        public Dictionary<string, CapRpcSignature> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ServiceEntry(string interfaceName) => InterfaceName = interfaceName;
    }

    private readonly Dictionary<ulong, ServiceEntry> _services = new();
    private ulong _nextHandle = 1;

    public ulong RegisterService(string interfaceName, params (int Id, string Name, CapRpcKind Input, CapRpcKind Output, Func<CapRpcValue, CapRpcValue> Handler)[] methods)
    {
        var handle = _nextHandle++;
        var entry = new ServiceEntry(interfaceName);
        foreach (var m in methods)
        {
            var sig = new CapRpcSignature(m.Id, m.Name, m.Input, m.Output);
            entry.Signatures.Add(sig);
            entry.Handlers[m.Id] = m.Handler;
            entry.ByName[m.Name] = sig;
        }
        _services[handle] = entry;
        return handle;
    }

    public string DescribeInterface(ulong handle) => GetEntry(handle).InterfaceName;

    public IReadOnlyList<CapRpcSignature> DescribeMembers(ulong handle) =>
        GetEntry(handle).Signatures.ToArray();

    public CapRpcSignature? Lookup(ulong handle, string memberName) =>
        GetEntry(handle).ByName.TryGetValue(memberName, out var sig) ? sig : null;

    public CapRpcValue Invoke(ulong handle, int methodId, CapRpcValue argument)
    {
        var entry = GetEntry(handle);
        if (methodId == 0)
        {
            if (argument.Kind == CapRpcKind.Word && argument.WordValue == -1)
                return CapRpcValue.Text(entry.InterfaceName);
            if (argument.Kind == CapRpcKind.Word && argument.WordValue >= 0 && argument.WordValue < entry.Signatures.Count)
                return CapRpcValue.Description(entry.Signatures[(int)argument.WordValue]);
            return CapRpcValue.Error(2); // unknown
        }

        if (!entry.Handlers.TryGetValue(methodId, out var handler))
            return CapRpcValue.Error(2); // unknown

        return handler(argument);
    }

    private ServiceEntry GetEntry(ulong handle)
    {
        if (!_services.TryGetValue(handle, out var entry))
            throw new InvalidOperationException($"Unknown CapRpc handle: {handle}");
        return entry;
    }
}
