using Vintagestory.API.Common.Entities;

namespace VSDirector.Rendering;

/// <summary>
/// Modded entities can have a model that extends well beyond the small
/// collision sphere supplied to the engine frustum culler. Keep their full
/// selection bounds visible to an offscreen camera without changing vanilla
/// culling for compact actors.
/// </summary>
internal static class DirectorOffscreenEntityBounds
{
    internal static double GetFrustumRadius(Entity entity, double verticalDistance)
    {
        double radius = entity.FrustumSphereRadius;
        var box = entity.SelectionBox;
        if (box is not null)
        {
            double size = entity.Properties.Client.Size;
            if (!double.IsFinite(size) || size <= 0d) size = 1d;
            double x = Math.Max(Math.Abs(box.X1), Math.Abs(box.X2)) * size;
            double y = Math.Max(Math.Abs(box.Y1), Math.Abs(box.Y2)) * size;
            double z = Math.Max(Math.Abs(box.Z1), Math.Abs(box.Z2)) * size;
            radius = Math.Max(radius, Math.Sqrt(x * x + y * y + z * z));
        }

        return Math.Max(radius, Math.Abs(verticalDistance) < 1d ? 1d : radius);
    }
}
