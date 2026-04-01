using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using OpenTK.Audio.OpenAL;
using Robust.Client.Audio.Sources;
using Robust.Client.ResourceManagement;
using Robust.Shared;
using Robust.Shared.Audio;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Utility;

namespace Robust.Client.Audio;

internal sealed partial class AudioManager : IAudioInternal
{
    [Shared.IoC.Dependency] private readonly IConfigurationManager _cfg = default!;
    [Shared.IoC.Dependency] private readonly ILogManager _logMan = default!;
    [Shared.IoC.Dependency] private readonly IReloadManager _reload = default!;
    [Shared.IoC.Dependency] private readonly IResourceCache _cache = default!;

    private Thread? _gameThread;

    private ALDevice _openALDevice;
    private ALContext _openALContext;

    private readonly Dictionary<int, LoadedAudioSample> _audioSampleBuffers = new();

    private readonly Dictionary<int, WeakReference<BaseAudioSource>> _audioSources =
        new();

    private readonly Dictionary<int, WeakReference<BufferedAudioSource>> _bufferedAudioSources =
        new();

    private readonly HashSet<string> _alcDeviceExtensions = new();
    private readonly HashSet<string> _alContextExtensions = new();
    private Attenuation _attenuation;

    public bool HasAlDeviceExtension(string extension) => _alcDeviceExtensions.Contains(extension);
    public bool HasAlContextExtension(string extension) => _alContextExtensions.Contains(extension);

    internal bool IsEfxSupported;

    internal ISawmill OpenALSawmill = default!;

    // ALC_SOFT_reopen_device support for audio device hot-switching.
    // Function pointer loaded at runtime via alcGetProcAddress.
    private unsafe delegate* unmanaged[Cdecl]<IntPtr, byte*, int*, byte> _alcReopenDeviceSOFT;

    // ALC_SOFT_system_events function pointers.
    private unsafe delegate* unmanaged[Cdecl]<int, int, int> _alcEventIsSupportedSOFT;
    private unsafe delegate* unmanaged[Cdecl]<int, int*, byte, byte> _alcEventControlSOFT;
    private unsafe delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void> _alcEventCallbackSOFT;

    // Flags set by the system event callback (from any thread).
    private volatile bool _defaultDeviceChanged;
    private volatile bool _deviceRemoved;

    // GCHandle to prevent 'this' from being collected while the callback is registered.
    private GCHandle _audioEventGCHandle;

    private void _audioCreateContext()
    {
        unsafe
        {
            _openALContext = ALC.CreateContext(_openALDevice, (int*) 0);
        }

        ALC.MakeContextCurrent(_openALContext);
        _checkAlcError(_openALDevice);
        _checkAlError();

        // Load up AL context extensions.
        var s = ALC.GetString(_openALDevice, AlcGetString.Extensions) ?? "";
        foreach (var extension in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            _alContextExtensions.Add(extension);
        }

        OpenALSawmill.Debug("OpenAL Vendor: {0}", AL.Get(ALGetString.Vendor));
        OpenALSawmill.Debug("OpenAL Renderer: {0}", AL.Get(ALGetString.Renderer));
        OpenALSawmill.Debug("OpenAL Version: {0}", AL.Get(ALGetString.Version));
    }

    private bool _audioOpenDevice()
    {
        var preferredDevice = _cfg.GetCVar(CVars.AudioDevice);

        // Open device.
        if (!string.IsNullOrEmpty(preferredDevice))
        {
            _openALDevice = ALC.OpenDevice(preferredDevice);
            if (_openALDevice == IntPtr.Zero)
            {
                OpenALSawmill.Warning("Unable to open preferred audio device '{0}': {1}. Falling back default.",
                    preferredDevice, ALC.GetError(ALDevice.Null));

                _openALDevice = ALC.OpenDevice(null);
            }
        }
        else
        {
            _openALDevice = ALC.OpenDevice(null);
        }

        _checkAlcError(_openALDevice);

        if (_openALDevice == IntPtr.Zero)
        {
            OpenALSawmill.Error("Unable to open OpenAL device! {1}", ALC.GetError(ALDevice.Null));
            return false;
        }

        // Load up ALC extensions.
        var s = ALC.GetString(_openALDevice, AlcGetString.Extensions) ?? "";
        foreach (var extension in s.Split(' '))
        {
            _alcDeviceExtensions.Add(extension);
        }
        return true;
    }

    private void InitializeAudio()
    {
        OpenALSawmill = _logMan.GetSawmill("clyde.oal");

        if (!_audioOpenDevice())
            return;

        // Create OpenAL context.
        _audioCreateContext();

        IsEfxSupported = HasAlDeviceExtension("ALC_EXT_EFX");

        // Load ALC_SOFT_reopen_device extension for audio device hot-switching.
        _loadReopenDeviceExtension();

        _cfg.OnValueChanged(CVars.AudioMasterVolume, SetMasterGain, true);

        _reload.Register("/Audio", "*.ogg");
        _reload.Register("/Audio", "*.wav");

        _reload.OnChanged += OnReload;
    }

    private unsafe void _loadReopenDeviceExtension()
    {
        // Load ALC_SOFT_reopen_device.
        if (HasAlDeviceExtension("ALC_SOFT_reopen_device"))
        {
            var ptr = ALC.GetProcAddress(_openALDevice, "alcReopenDeviceSOFT");
            if (ptr != IntPtr.Zero)
            {
                _alcReopenDeviceSOFT =
                    (delegate* unmanaged[Cdecl]<IntPtr, byte*, int*, byte>) ptr;
                OpenALSawmill.Debug("Loaded alcReopenDeviceSOFT.");
            }
        }
        else
        {
            OpenALSawmill.Debug("ALC_SOFT_reopen_device not supported.");
            return; // No point loading system events without reopen support.
        }

        // Load ALC_SOFT_system_events for device change notifications.
        if (!HasAlDeviceExtension("ALC_SOFT_system_events"))
        {
            OpenALSawmill.Debug("ALC_SOFT_system_events not supported, will not detect default device changes.");
            return;
        }

        var pIsSup = ALC.GetProcAddress(_openALDevice, "alcEventIsSupportedSOFT");
        var pCtrl = ALC.GetProcAddress(_openALDevice, "alcEventControlSOFT");
        var pCb = ALC.GetProcAddress(_openALDevice, "alcEventCallbackSOFT");

        if (pIsSup == IntPtr.Zero || pCtrl == IntPtr.Zero || pCb == IntPtr.Zero)
        {
            OpenALSawmill.Warning("ALC_SOFT_system_events advertised but functions not found.");
            return;
        }

        _alcEventIsSupportedSOFT = (delegate* unmanaged[Cdecl]<int, int, int>) pIsSup;
        _alcEventControlSOFT = (delegate* unmanaged[Cdecl]<int, int*, byte, byte>) pCtrl;
        _alcEventCallbackSOFT = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>) pCb;

        // ALC_EVENT_TYPE_DEFAULT_DEVICE_CHANGED_SOFT = 0x19D6
        // ALC_EVENT_TYPE_DEVICE_REMOVED_SOFT = 0x19D8
        // ALC_PLAYBACK_DEVICE_SOFT = 0x19D4
        // ALC_EVENT_SUPPORTED_SOFT = 0x19D9
        const int eventTypeDefaultChanged = 0x19D6;
        const int eventTypeDeviceRemoved = 0x19D8;
        const int playbackDevice = 0x19D4;
        const int eventSupported = 0x19D9;

        var defaultChangeSupported = _alcEventIsSupportedSOFT(eventTypeDefaultChanged, playbackDevice) == eventSupported;
        var deviceRemovedSupported = _alcEventIsSupportedSOFT(eventTypeDeviceRemoved, playbackDevice) == eventSupported;

        if (!defaultChangeSupported && !deviceRemovedSupported)
        {
            OpenALSawmill.Debug("No audio device events supported on this backend.");
            return;
        }

        // Pin ourselves so the callback pointer stays valid.
        _audioEventGCHandle = GCHandle.Alloc(this);

        // Register callback. kcat says: don't call OpenAL from the callback, just set a flag.
        _alcEventCallbackSOFT(
            (IntPtr) (delegate* unmanaged[Cdecl]<int, int, IntPtr, int, IntPtr, IntPtr, void>) &OnAlcSystemEvent,
            (IntPtr) GCHandle.ToIntPtr(_audioEventGCHandle));

        // Enable supported events.
        var eventsToEnable = stackalloc int[2];
        var eventCount = 0;

        if (defaultChangeSupported)
        {
            eventsToEnable[eventCount++] = eventTypeDefaultChanged;
            OpenALSawmill.Debug("Enabled ALC_EVENT_TYPE_DEFAULT_DEVICE_CHANGED_SOFT.");
        }

        if (deviceRemovedSupported)
        {
            eventsToEnable[eventCount++] = eventTypeDeviceRemoved;
            OpenALSawmill.Debug("Enabled ALC_EVENT_TYPE_DEVICE_REMOVED_SOFT.");
        }

        _alcEventControlSOFT(eventCount, eventsToEnable, 1); // enable = ALC_TRUE

        OpenALSawmill.Info("Registered for ALC_SOFT_system_events audio device notifications.");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void OnAlcSystemEvent(
        int eventType, int deviceType, IntPtr device,
        int length, IntPtr message, IntPtr userParam)
    {
        // Called from OpenAL's internal thread. Only set a flag.
        var self = (AudioManager) GCHandle.FromIntPtr(userParam).Target!;

        switch (eventType)
        {
            case 0x19D6: // ALC_EVENT_TYPE_DEFAULT_DEVICE_CHANGED_SOFT
                self._defaultDeviceChanged = true;
                break;
            case 0x19D8: // ALC_EVENT_TYPE_DEVICE_REMOVED_SOFT
                self._deviceRemoved = true;
                break;
        }
    }

    private unsafe void _tryReopenDevice(string? newDeviceName)
    {
        if (_alcReopenDeviceSOFT == null)
            return;

        byte result;
        if (newDeviceName == null)
        {
            result = _alcReopenDeviceSOFT((IntPtr) _openALDevice, null, null);
        }
        else
        {
            var nameBytes = System.Text.Encoding.UTF8.GetBytes(newDeviceName + '\0');
            fixed (byte* namePtr = nameBytes)
            {
                result = _alcReopenDeviceSOFT((IntPtr) _openALDevice, namePtr, null);
            }
        }

        if (result != 0) // ALC_TRUE
        {
            OpenALSawmill.Info("Reopened audio device: {0}", newDeviceName ?? "(default)");

            // Re-cache device extensions — they may differ per device.
            _alcDeviceExtensions.Clear();
            var s = ALC.GetString(_openALDevice, AlcGetString.Extensions) ?? "";
            foreach (var ext in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                _alcDeviceExtensions.Add(ext);
            }
        }
        else
        {
            OpenALSawmill.Error("Failed to reopen audio device '{0}': {1}",
                newDeviceName ?? "(default)", ALC.GetError(_openALDevice));
        }
    }

    /// <inheritdoc />
    public unsafe void CheckAudioDeviceChange()
    {
        if (_alcReopenDeviceSOFT == null)
            return;

        // Check if the system event callback flagged a device removal.
        if (_deviceRemoved)
        {
            _deviceRemoved = false;
            OpenALSawmill.Warning("Audio device removed, attempting to reopen on default.");
            _tryReopenDevice(null);
            return;
        }

        // Check if the system event callback flagged a default device change.
        if (!_defaultDeviceChanged)
            return;

        _defaultDeviceChanged = false;

        // Only auto-switch if user hasn't pinned a specific device.
        var preferredDevice = _cfg.GetCVar(CVars.AudioDevice);
        if (!string.IsNullOrEmpty(preferredDevice))
        {
            OpenALSawmill.Debug("Default device changed but user has preferred device '{0}' set, not switching.",
                preferredDevice);
            return;
        }

        var newDefault = ALC.GetString(ALDevice.Null, AlcGetString.DefaultAllDevicesSpecifier);
        OpenALSawmill.Info("Default audio device changed, switching to: {0}", newDefault);
        _tryReopenDevice(null); // null = reopen on current OS default
    }

    private void OnReload(ResPath args)
    {
        if (args.Extension != "ogg" &&
            args.Extension != "wav")
        {
            return;
        }

        _cache.ReloadResource<AudioResource>(args);
    }

    internal bool IsMainThread()
    {
        return Thread.CurrentThread == _gameThread;
    }

    private static void RemoveEfx((int sourceHandle, int filterHandle) handles)
    {
        if (handles.filterHandle != 0)
            ALC.EFX.DeleteFilter(handles.filterHandle);
    }

    private void _checkAlcError(ALDevice device,
        [CallerMemberName] string callerMember = "",
        [CallerLineNumber] int callerLineNumber = -1)
    {
        var error = ALC.GetError(device);
        if (error != AlcError.NoError)
        {
            OpenALSawmill.Error("[{0}:{1}] ALC error: {2}", callerMember, callerLineNumber, error);
        }
    }

    internal void LogError(string message)
    {
        OpenALSawmill.Error(message);
    }

    /// <summary>
    /// Like _checkAlError but allows custom data to be passed in as relevant.
    /// </summary>
    internal void LogALError(ALErrorInterpolatedStringHandler message, [CallerMemberName] string callerMember = "", [CallerLineNumber] int callerLineNumber = -1)
    {
        if (message.Error != ALError.NoError)
        {
            OpenALSawmill.Error("[{0}:{1}] AL error: {2}, {3}. Stacktrace is {4}", callerMember, callerLineNumber, message.Error, message.ToStringAndClear(), Environment.StackTrace);
        }
    }

    public void _checkAlError([CallerMemberName] string callerMember = "", [CallerLineNumber] int callerLineNumber = -1)
    {
        var error = AL.GetError();
        if (error != ALError.NoError)
        {
            OpenALSawmill.Error("[{0}:{1}] AL error: {2}", callerMember, callerLineNumber, error);
        }
    }

    private sealed class LoadedAudioSample
    {
        public readonly int BufferHandle;

        public LoadedAudioSample(int bufferHandle)
        {
            BufferHandle = bufferHandle;
        }
    }

    [InterpolatedStringHandler]
    internal ref struct ALErrorInterpolatedStringHandler
    {
        private DefaultInterpolatedStringHandler _handler;
        public ALError Error;

        public ALErrorInterpolatedStringHandler(int literalLength, int formattedCount, out bool shouldAppend)
        {
            Error = AL.GetError();
            if (Error == ALError.NoError)
            {
                shouldAppend = false;
                _handler = default;
            }
            else
            {
                shouldAppend = true;
                _handler = new DefaultInterpolatedStringHandler(literalLength, formattedCount);
            }
        }

        public string ToStringAndClear() => _handler.ToStringAndClear();
        public override string ToString() => _handler.ToString();
        public void AppendLiteral(string value) => _handler.AppendLiteral(value);
        public void AppendFormatted<T>(T value) => _handler.AppendFormatted(value);
        public void AppendFormatted<T>(T value, string? format) => _handler.AppendFormatted(value, format);
    }
}
