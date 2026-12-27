using System;
using Nini.Config;
using OpenSim.Framework.ServiceAuth;
using OpenSim.Framework.Servers.HttpServer;
using OpenSim.Server.Base;
using OpenSim.Server.Handlers.Base;
using OpenSim.Server.Handlers.Inventory;
using OpenSim.Services.Interfaces;

namespace OpenSim.Robust.Protection;

public class ProtectedInventoryConnector : ServiceConnector
{
    public ProtectedInventoryConnector(IConfigSource config, IHttpServer server, string configName)
        : base(config, server, configName)
    {
        string section = string.IsNullOrEmpty(configName) ? "InventoryService" : configName;
        var settings = config.Configs[section] ?? throw new InvalidOperationException("Missing [" + section + "]");
        string backend = settings.GetString("LocalServiceModule", "");
        if (string.IsNullOrWhiteSpace(backend)) throw new InvalidOperationException("Missing inventory backend");
        var service = ServerUtils.LoadPlugin<IInventoryService>(backend, new object[] { config, section })
            ?? throw new InvalidOperationException("Cannot load inventory backend: " + backend);
        var auth = ServiceAuth.Create(config, section);
        server.AddStreamHandler(new ProtectedInventoryPostHandler(
            GuardProxy.Wrap<IInventoryService>(service, ProtectionRuntime.Get(config)), auth));
    }
}
