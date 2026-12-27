using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using OpenSim.Framework;
using OpenSim.Framework.ServiceAuth;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Server.Handlers.Asset;
using OpenSim.Services.Interfaces;

namespace OpenSim.Robust.Protection;

internal static class RequestSource
{
    private static readonly AsyncLocal<string?> CurrentIp = new();
    public static string IP => CurrentIp.Value ?? "internal";
    public static IDisposable Enter(IOSHttpRequest request)
    {
        string? previous = CurrentIp.Value;
        IPAddress? address = request.RemoteIPEndPoint?.Address;
        if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
        CurrentIp.Value = address?.ToString() ?? "unknown";
        return new Scope(previous);
    }
    private sealed class Scope(string? previous) : IDisposable
    {
        public void Dispose() => CurrentIp.Value = previous;
    }
}

internal sealed class ProtectedAssetPostHandler(IAssetService service, IServiceAuth auth)
    : AssetServerPostHandler(service, auth)
{
    protected override byte[] ProcessRequest(string path, Stream request, IOSHttpRequest httpRequest, IOSHttpResponse httpResponse)
    {
        using var scope = RequestSource.Enter(httpRequest);
        return base.ProcessRequest(path, request, httpRequest, httpResponse);
    }
}

public class GuardProxy : DispatchProxy
{
    private object _backend = null!;
    private ProtectionRuntime _guard = null!;

    internal static T Wrap<T>(T backend, ProtectionRuntime guard) where T : class
    {
        T service = Create<T, GuardProxy>();
        var proxy = (GuardProxy)(object)service;
        proxy._backend = backend;
        proxy._guard = guard;
        return service;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method == null) throw new ArgumentNullException(nameof(method));
        if (_guard.Enabled && args != null && _backend is IAssetService)
        {
            if (method.Name == nameof(IAssetService.Store) && args[0] is AssetBase asset)
            {
                bool candidate = TransferLedger.InteractiveCandidate(asset.CreatorID, asset.Name);
                if (!_guard.Admit(RequestSource.IP, asset.Data?.LongLength ?? 0, candidate)) return string.Empty;
            }
            else if (method.Name == nameof(IAssetService.UpdateContent) && args.Length == 2 && args[1] is byte[] data)
            {
                // UpdateContent provides no creator metadata; never grant it the reserve.
                if (!_guard.Admit(RequestSource.IP, data.LongLength, false)) return false;
            }
        }
        try { return method.Invoke(_backend, args); }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
}
