using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using VSDirector.Rendering;
using HarmonyLib;

internal static class DirectorOffscreenEntityBoundsChecks
{
    private sealed class ProbeEntity : Entity
    {
        internal ProbeEntity(double radius)
        {
            Properties = new EntityProperties { Client = new EntityClientProperties([], new()) { Size = 1f } };
            Radius = radius;
        }

        internal double Radius { get; }

        public override double FrustumSphereRadius => Radius;
    }

    internal static void Run()
    {
        var cart = new ProbeEntity(1.5) { SelectionBox = new Cuboidf(-2f, 0f, -0.5f, 2f, 1.25f, 0.5f) };
        Type bounds = typeof(DirectorOffscreenViewRequest).Assembly.GetType(
            "VSDirector.Rendering.DirectorOffscreenEntityBounds", true)!;
        var getRadius = AccessTools.Method(bounds, "GetFrustumRadius")!;
        double extended = (double)getRadius.Invoke(null, [cart, 4d])!;
        if (extended < Math.Sqrt(4d + 1.5625d + .25d))
            throw new Exception($"Large modded entity bounds were clipped at the base sphere radius ({extended}).");

        var compact = new ProbeEntity(3d) { SelectionBox = new Cuboidf(-.5f, 0f, -.5f, .5f, 1.8f, .5f) };
        if ((double)getRadius.Invoke(null, [compact, 0d])! != 3d)
            throw new Exception("Compact entity culling should retain the engine radius.");
        if ((double)getRadius.Invoke(null, [compact, 0.5d])! != 3d)
            throw new Exception("Near-camera entity culling should not shrink the engine radius.");

        Console.WriteLine("PASS offscreen frustum bounds retain extended modded vehicle models and vanilla compact radius");
    }
}
