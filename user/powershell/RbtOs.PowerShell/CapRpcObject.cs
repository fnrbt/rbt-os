using System.Dynamic;
using System.Linq.Expressions;

namespace RbtOs.PowerShell;

/// <summary>
/// COM-inspired dynamic capability proxy exposing an rbt-os <c>CapRpc</c> service's
/// <c>describe</c> / <c>lookup</c> / <c>invoke</c> members as native PowerShell properties
/// and methods with shape-cached dispatch (mirroring Dinah's shape-cached <c>CapRpc</c> access).
/// </summary>
public sealed class CapRpcObject : IDynamicMetaObjectProvider
{
    private readonly ICapRpcClient _client;
    private readonly ulong _handle;
    private readonly string _interfaceName;
    private readonly Dictionary<string, CapRpcSignature> _shapeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CapRpcObject> _childCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public CapRpcObject(ICapRpcClient client, ulong handle)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _handle = handle;
        _interfaceName = _client.DescribeInterface(handle);

        foreach (var sig in _client.DescribeMembers(handle))
        {
            _shapeCache[sig.Name] = sig;
        }
    }

    public ulong Handle => _handle;
    public string InterfaceName => _interfaceName;
    public int CachedMemberCount => _shapeCache.Count;

    public IReadOnlyList<string> GetMemberNames()
    {
        var names = new List<string>();
        lock (_lock)
        {
            names.AddRange(_shapeCache.Keys);
        }

        if (string.Equals(_interfaceName, "Environment/1", StringComparison.OrdinalIgnoreCase))
        {
            var svcSig = ResolveMember("service");
            if (svcSig.HasValue)
            {
                for (var i = 0; i < 65536; i++)
                {
                    var reply = _client.Invoke(_handle, svcSig.Value.Id, CapRpcValue.Word(i));
                    if (reply.Kind == CapRpcKind.Text && !string.IsNullOrEmpty(reply.TextValue))
                    {
                        if (!names.Contains(reply.TextValue, StringComparer.OrdinalIgnoreCase))
                            names.Add(reply.TextValue);
                        continue;
                    }
                    break;
                }
            }
        }
        return names.ToArray();
    }

    /// <summary>
    /// Resolves a member signature from the local shape cache, falling back to
    /// <see cref="ICapRpcClient.Lookup"/> on a miss.
    /// </summary>
    public CapRpcSignature? ResolveMember(string name)
    {
        lock (_lock)
        {
            if (_shapeCache.TryGetValue(name, out var cached))
                return cached;
        }

        var looked = _client.Lookup(_handle, name);
        if (looked.HasValue)
        {
            lock (_lock)
                _shapeCache[name] = looked.Value;
        }
        return looked;
    }

    public object? InvokeMemberByName(string name, object?[] args)
    {
        var sig = ResolveMember(name)
            ?? throw new MissingMethodException(_interfaceName, name);

        var rpcArg = args.Length == 0 ? CapRpcValue.Empty : CapRpcValue.FromClrObject(args[0]);
        var reply = _client.Invoke(_handle, sig.Id, rpcArg);
        if (reply.Kind == CapRpcKind.Object)
            return new CapRpcObject(_client, reply.HandleValue);

        return reply.ToClrObject();
    }

    public object? GetPropertyByName(string name)
    {
        if (string.Equals(name, nameof(InterfaceName), StringComparison.OrdinalIgnoreCase))
            return _interfaceName;
        if (string.Equals(name, nameof(Handle), StringComparison.OrdinalIgnoreCase))
            return _handle;

        var sig = ResolveMember(name);
        if (!sig.HasValue)
        {
            // Environment/1 services resolve directly as properties ($cap.linux, $cap.fonts, ...).
            if (string.Equals(_interfaceName, "Environment/1", StringComparison.OrdinalIgnoreCase))
            {
                lock (_lock)
                {
                    if (_childCache.TryGetValue(name, out var cachedChild))
                        return cachedChild;
                }

                var resolveSig = ResolveMember("resolve");
                if (resolveSig.HasValue)
                {
                    var resolved = _client.Invoke(_handle, resolveSig.Value.Id, CapRpcValue.Text(name));
                    if (resolved.Kind == CapRpcKind.Object)
                    {
                        var child = new CapRpcObject(_client, resolved.HandleValue);
                        lock (_lock)
                            _childCache[name] = child;
                        return child;
                    }
                }
            }
            throw new MissingMemberException(_interfaceName, name);
        }

        // Zero-input CapRpc methods behave cleanly as readable PowerShell properties.
        if (sig.Value.Input == CapRpcKind.Empty)
        {
            var reply = _client.Invoke(_handle, sig.Value.Id, CapRpcValue.Empty);
            if (reply.Kind == CapRpcKind.Object)
                return new CapRpcObject(_client, reply.HandleValue);
            return reply.ToClrObject();
        }

        throw new InvalidOperationException($"CapRpc member '{_interfaceName}.{name}' requires an argument of kind {sig.Value.Input}.");
    }

    public DynamicMetaObject GetMetaObject(Expression parameter) =>
        new CapRpcMetaObject(parameter, this);

    private sealed class CapRpcMetaObject : DynamicMetaObject
    {
        private readonly CapRpcObject _target;

        public CapRpcMetaObject(Expression parameter, CapRpcObject target)
            : base(parameter, BindingRestrictions.Empty, target)
        {
            _target = target;
        }

        public override IEnumerable<string> GetDynamicMemberNames() => _target.GetMemberNames();

        public override DynamicMetaObject BindGetMember(GetMemberBinder binder)
        {
            var call = Expression.Call(
                Expression.Convert(Expression, typeof(CapRpcObject)),
                typeof(CapRpcObject).GetMethod(nameof(GetPropertyByName))!,
                Expression.Constant(binder.Name));

            return new DynamicMetaObject(
                call,
                BindingRestrictions.GetTypeRestriction(Expression, typeof(CapRpcObject)));
        }

        public override DynamicMetaObject BindInvokeMember(InvokeMemberBinder binder, DynamicMetaObject[] args)
        {
            var argArray = Expression.NewArrayInit(
                typeof(object),
                args.Select(a => Expression.Convert(a.Expression, typeof(object))));

            var call = Expression.Call(
                Expression.Convert(Expression, typeof(CapRpcObject)),
                typeof(CapRpcObject).GetMethod(nameof(InvokeMemberByName))!,
                Expression.Constant(binder.Name),
                argArray);

            return new DynamicMetaObject(
                call,
                BindingRestrictions.GetTypeRestriction(Expression, typeof(CapRpcObject)));
        }
    }
}
