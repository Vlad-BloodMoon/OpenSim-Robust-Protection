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
using OpenSim.Server.Handlers.Inventory;
using OpenSim.Services.Interfaces;

namespace OpenSim.Robust.Protection;

// Context is established inside the stock authenticated handler, not from caller headers.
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

internal sealed class ProtectedInventoryPostHandler(IInventoryService service, IServiceAuth auth)
    : XInventoryConnectorPostHandler(service, auth)
{
    protected override byte[] ProcessRequest(string path, Stream request, IOSHttpRequest httpRequest, IOSHttpResponse httpResponse)
    {
        using var scope = RequestSource.Enter(httpRequest);
        return base.ProcessRequest(path, request, httpRequest, httpResponse);
    }
}

// DispatchProxy delegates the full native interface, including methods added to it.
// The backend remains the existing OpenSimulator service.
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
        if (_guard.Enabled && args != null)
        {
            if (_backend is IAssetService)
            {
                if (method.Name == nameof(IAssetService.Store) && args[0] is AssetBase asset)
                {
                    if (!_guard.AdmitAsset(RequestSource.IP, asset.Data?.LongLength ?? 0)) return string.Empty;
                }
                else if (method.Name == nameof(IAssetService.UpdateContent) && args.Length == 2 && args[1] is byte[] data)
                {
                    if (!_guard.AdmitAsset(RequestSource.IP, data.LongLength)) return false;
                }
            }
            else if (_backend is IInventoryService)
            {
                if (method.Name == nameof(IInventoryService.AddItem) && args[0] is InventoryItemBase item)
                {
                    if (!_guard.AdmitInventory(RequestSource.IP, item.Owner.ToString())) return false;
                }
                else if (method.Name == nameof(IInventoryService.AddFolder) && args[0] is InventoryFolderBase folder)
                {
                    if (!_guard.AdmitInventory(RequestSource.IP, folder.Owner.ToString())) return false;
                }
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
