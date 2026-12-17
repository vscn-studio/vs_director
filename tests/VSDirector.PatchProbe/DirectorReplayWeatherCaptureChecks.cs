using System.Collections;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using VSDirector;
using VSDirector.Data;

internal static class DirectorReplayWeatherCaptureChecks
{
    internal static void Run()
    {
        Type type = typeof(VSDirectorModSystem).Assembly.GetType("VSDirector.Replay.DirectorReplayManager", true)!;
        var manager = RuntimeHelpers.GetUninitializedObject(type);
        var weather = (WeatherSystemClient)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        var entity = new EntityPlayer();
        entity.Pos.SetPos(-.1, 110, 32);
        Type playerType = typeof(ClientMain).Assembly.GetType("Vintagestory.Client.NoObf.ClientPlayer", true)!;
        Type playerDataType = typeof(ClientMain).Assembly.GetType(
            "Vintagestory.Client.NoObf.ClientWorldPlayerData", true)!;
        object playerData = RuntimeHelpers.GetUninitializedObject(playerDataType);
        AccessTools.Field(playerDataType, "entityplayer").SetValue(playerData, entity);
        object player = RuntimeHelpers.GetUninitializedObject(playerType);
        AccessTools.Field(playerType, "worlddata").SetValue(player, playerData);
        var world = ProbeDispatchProxy.Create<IClientWorldAccessor>((method, _) => method.Name switch
        {
            "get_Player" => player,
            "get_BlockAccessor" => throw new InvalidOperationException("Weather capture queried live terrain."),
            _ => ProbeDispatchProxy.DefaultValue(method.ReturnType)
        });
        int lookups = 0;
        var loader = ProbeDispatchProxy.Create<IModLoader>((method, _) =>
        {
            if (method.Name != "GetModSystem") return ProbeDispatchProxy.DefaultValue(method.ReturnType);
            lookups++;
            return weather;
        });
        var api = ProbeDispatchProxy.Create<ICoreClientAPI>((method, _) => method.Name switch
        {
            "get_ModLoader" => loader,
            "get_World" => world,
            _ => ProbeDispatchProxy.DefaultValue(method.ReturnType)
        });
        AccessTools.Field(type, "capi").SetValue(manager, api);
        var document = new DirectorReplayDocument { Id = Guid.NewGuid() };
        var v3 = AccessTools.Property(typeof(DirectorReplayDocument), "UseV3Pages");
        var events = (IEnumerable)AccessTools.Property(typeof(DirectorReplayDocument), "WeatherEvents").GetValue(document)!;
        var capture = AccessTools.Method(type, "CaptureWeather");
        void Observe(double time) => capture.Invoke(manager, [document, time]);
        T Read<T>(object sample, string field) => (T)AccessTools.Property(sample.GetType(), field).GetValue(sample)!;

        var wind = GlobalConstants.CurrentWindSpeedClient;
        var saved = wind.Clone();
        try
        {
            Observe(0);
            if (lookups != 0) throw new InvalidOperationException("Legacy capture accessed V3 weather.");
            v3.SetValue(document, true);
            Observe(0);
            if (events.Cast<object>().Any()) throw new InvalidOperationException("Missing weather became a clear sky.");
            weather.clientClimateCond = new ClimateCondition { Rainfall = .5f };
            wind.Set(3, 0, 4);
            Observe(0);
            weather.clientClimateCond.Rainfall = .75f;
            Observe(.1);
            Observe(.25);
            Observe(1);
            wind.Set(0, 0, 0);
            Observe(1.25);
            entity.Pos.Dimension = 3;
            Observe(1.25);
            weather.clientClimateCond.Rainfall = float.NaN;
            Observe(2);
            var samples = events.Cast<object>().ToArray();
            if (lookups != 1 || samples.Length != 3
                || Read<int>(samples[0], "ChunkX") != -1 || Read<int>(samples[0], "ChunkZ") != 1
                || Read<float>(samples[0], "WindSpeed") != 5 || Read<float>(samples[0], "Rainfall") != .5f
                || Read<double>(samples[1], "TimeSeconds") != .25d || Read<float>(samples[1], "Rainfall") != .75f
                || Read<int>(samples[2], "Dimension") != 3 || Read<float>(samples[2], "WindSpeed") != 0)
                throw new InvalidOperationException("Weather capture lost a sampled change, recorded duplicate values or retained invalid weather.");
            Console.WriteLine("PASS cached player weather sampling preserves rain, wind speed, chunk and pause boundaries");
        }
        finally { wind.Set(saved.X, saved.Y, saved.Z); }
    }
}
