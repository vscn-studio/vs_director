using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace VSDirector.Replay;

// The timeline plays the recorded audio. Reconstructed block entities still
// expect a working loop handle and some recreate it every tick if !IsPlaying.
// Never reserve an OpenAL source for these otherwise suppressed duplicates.
internal sealed class DirectorReplayWorldLoop(SoundParams parameters, DirectorReplayWorldLoop.Session session) : ILoadedSound
{
    internal sealed class Session
    {
        internal SoundParams? TimelineLoad;
        internal bool Closed;
        internal int Suppressed;

        internal bool IsCandidate(SoundParams? sound)
            => !Closed && sound is { ShouldLoop: true, RelativePosition: false, Position: not null, Location: not null }
                && !ReferenceEquals(sound, TimelineLoad);
    }

    private bool disposed;
    private bool playing;
    private bool paused;
    public SoundParams Params => parameters;
    public bool IsDisposed => disposed || session.Closed;
    public bool IsReady => !IsDisposed;
    public bool IsPlaying => playing && !IsDisposed;
    public bool IsPaused => paused && !IsDisposed;
    public bool HasStopped => !IsPlaying && !IsPaused;
    public bool IsFadingIn => false;
    public bool IsFadingOut => false;
    public int Channels => 1;
    public float SoundLengthSeconds => 0f;
    public float PlaybackPosition { get; set; }

    public void Start() { playing = !IsDisposed; paused = false; }
    public void Stop() { playing = paused = false; }
    public void Pause() { if (IsPlaying) { paused = true; playing = false; } }
    public void Toggle(bool on) { if (on) Start(); else Stop(); }
    public void Dispose() { Stop(); disposed = true; }
    public void SetPitch(float val) => Params.Pitch = val;
    public void SetPitchOffset(float val) { }
    public void SetVolume(float val) => Params.Volume = val;
    public void SetVolume() { }
    public void SetPosition(Vec3f position) => Params.Position = position;
    public void SetPosition(float x, float y, float z) => Params.Position.Set(x, y, z);
    public void SetLooping(bool on) => Params.ShouldLoop = on;
    public void SetLowPassfiltering(float value) => Params.LowPassFilter = value;
    public void SetReverb(float reverbDecayTime) => Params.ReverbDecayTime = reverbDecayTime;
    public bool HasReverbStopped(long elapsedMilliseconds) => true;

    public void FadeTo(double newVolume, float duration, Action<ILoadedSound>? onFaded)
    {
        if (IsDisposed) return;
        SetVolume((float)newVolume);
        onFaded?.Invoke(this);
    }

    public void FadeOut(float seconds, Action<ILoadedSound>? onFadedOut) => FadeTo(0, seconds, onFadedOut);
    public void FadeIn(float seconds, Action<ILoadedSound>? onFadedIn) => FadeTo(1, seconds, onFadedIn);
    public void FadeOutAndStop(float seconds) { SetVolume(0); Stop(); }
}
