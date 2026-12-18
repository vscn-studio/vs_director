using Vintagestory.API.Server;

namespace VSDirector;

public sealed class DirectorServerConfig
{
    public int MaxAnchorRadiusChunks { get; set; } = 4;

    public int AnchorTimeoutSeconds { get; set; } = 5;

    public int ResendIntervalMs { get; set; } = 1000;

    public bool AllowCrossDimensionAnchors { get; set; } = true;

    public bool AllowClientOnlyFeaturesByDefault { get; set; } = true;

    internal static DirectorServerConfig Load(ICoreServerAPI api)
    {
        const string fileName = "VSDirectorServer.json";
        try
        {
            DirectorServerConfig config = api.LoadModConfig<DirectorServerConfig>(fileName) ?? new DirectorServerConfig();
            api.StoreModConfig(config, fileName);
            return config;
        }
        catch (Exception ex)
        {
            api.Logger.Warning("VS Director: failed to load server config: {0}", ex.Message);
            return new DirectorServerConfig();
        }
    }
}
