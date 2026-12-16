using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace VSDirector.Compatibility;

internal static class DirectorClientCompatibility
{
    internal static readonly Func<PlayerCamera, float> GetFov = DirectorGameCompatibility.Getter<PlayerCamera, float>("Fov");
    internal static readonly Action<PlayerCamera, float> SetFov = DirectorGameCompatibility.Setter<PlayerCamera, float>("Fov");
    internal static void SetDirectorValue(this GuiElementEditableTextBase input, string value, bool setCaretPosToEnd = true)
        => input.SetValue(value, setCaretPosToEnd);
}
