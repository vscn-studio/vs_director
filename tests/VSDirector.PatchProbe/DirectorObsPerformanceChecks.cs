using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;

internal static class DirectorObsPerformanceChecks
{
    internal static void Run()
    {
        var assembly = typeof(VSDirector.VSDirectorModSystem).Assembly;
        var pacing = AccessTools.Method(assembly.GetType("VSDirector.Rendering.DirectorObsFramePacing", true), "IsDue")!;
        long slot = -1;
        bool Due(long milliseconds, int rate)
        {
            object[] args = [milliseconds, rate, slot];
            bool result = (bool)pacing.Invoke(null, args)!;
            slot = (long)args[2];
            return result;
        }
        if (!Due(0, 30) || Due(10, 30) || !Due(34, 30) || Due(35, 30)
            || !Due(1000, 30) || Due(1001, 30))
            throw new Exception("OBS frame pacing must skip repeated slots and avoid catch-up renders.");

        if (!OperatingSystem.IsWindows()) return;
        var type = assembly.GetType("VSDirector.Rendering.DirectorObsSharedTransport", true)!;
        using var transport = (IDisposable)Activator.CreateInstance(type,
            BindingFlags.Instance | BindingFlags.NonPublic, null, [4, 3], null)!;
        using var map = MemoryMappedFile.OpenExisting("Local\\VSDirector.Live");
        using var view = map.CreateViewAccessor();
        byte[] source = Enumerable.Range(0, 48).Select(i => (byte)(i * 5)).ToArray();
        IntPtr pixels = Marshal.AllocHGlobal(source.Length);
        try
        {
            Marshal.Copy(source, 0, pixels, source.Length);
            var publish = AccessTools.Method(type, "PublishVideo")!;
            for (int i = 1; i <= 3; i++)
            {
                source[0] = (byte)i;
                Marshal.Copy(source, 0, pixels, source.Length);
                publish.Invoke(transport, [pixels, (long)i * 100]);
                int active = view.ReadInt32(40);
                byte[] actual = new byte[source.Length];
                view.ReadArray(512L + active * source.Length, actual, 0, actual.Length);
                if (view.ReadInt64(48) != i || view.ReadInt64(56) != i * 100L || !source.SequenceEqual(actual))
                    throw new Exception("OBS shared frame publication lost bytes or metadata.");
            }
        }
        finally { Marshal.FreeHGlobal(pixels); }
        Console.WriteLine("PASS OBS frame pacing and shared-memory frame publication");
    }
}
