// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Net.Wifi;
using Android.OS;

namespace AgOpenWeb.Android;

/// <summary>
/// Foreground service that owns the in-process guidance backend (<see cref="AndroidBackendHost"/>)
/// for the all-in-one launcher. A foreground service with a persistent notification is what keeps
/// Android from killing the process — so the 100 Hz control loop, UDP to the AiO hardware, and the
/// LAN web feed keep running while the WebView Activity is backgrounded (or the screen is off).
///
/// Type = specialUse: this is a long-running guidance host, not a fit for dataSync (Android 15 caps
/// it at a few hours/day) or a companion-device association. specialUse has no daily limit and needs
/// no prerequisite, which suits a sideloaded in-cab app.
/// </summary>
[Service(
    Name = "com.agopenweb.android.BackendService",
    Exported = false,
    ForegroundServiceType = global::Android.Content.PM.ForegroundService.TypeSpecialUse)]
internal sealed class BackendService : Service
{
    // _v2: channel settings are immutable once created, so bumping the id is the only way to
    // turn OFF the launcher-icon badge that the original "agopenweb_host" channel showed.
    private const string ChannelId = "agopenweb_host_v2";
    private const string OldChannelId = "agopenweb_host";
    private const int NotificationId = 1;

    private static AndroidBackendHost? _host;
    private static readonly object Gate = new();
    private static WifiManager.WifiLock? _wifiLock;
    private static WifiManager.MulticastLock? _multicastLock;

    /// <summary>Completes with the bound server port once the backend is serving, so the WebView
    /// Activity can wait for the host before it navigates to localhost (avoids a blank "connection
    /// refused" first paint). Recreated per service start.</summary>
    public static TaskCompletionSource<int> HostReady { get; private set; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    // How long the host waits for the tablet's storage before it says it could not start.
    private const int DataFolderWaitSeconds = 60;
    private const int DataFolderLookMs = 250;

    public static void Start(Context context)
    {
        // A window opened after a start that failed waits for this start, not for the answer of that one.
        lock (Gate)
        {
            if (_host == null && HostReady.Task.IsCompleted)
                HostReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var intent = new Intent(context, typeof(BackendService));
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
            context.StartForegroundService(intent);
        else
            context.StartService(intent);
    }

    /// <summary>Stop the host (the user chose Exit). <see cref="OnDestroy"/> saves state.</summary>
    public static void Stop(Context context) => context.StopService(new Intent(context, typeof(BackendService)));

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        CreateNotificationChannel();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        // Enter the foreground immediately (must happen within ~5 s of StartForegroundService).
        var notification = BuildNotification();
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            StartForeground(NotificationId, notification, global::Android.Content.PM.ForegroundService.TypeSpecialUse);
        else
            StartForeground(NotificationId, notification);

        AcquireNetworkLocks();

        // Build + start the backend once, off the main thread (DI graph + VM + server bind).
        lock (Gate)
        {
            if (_host == null)
            {
                if (HostReady.Task.IsCompleted)
                    HostReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var host = new AndroidBackendHost();
                var ready = HostReady;
                _host = host;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        if (!await WaitForDataFolderAsync(host).ConfigureAwait(false)) return;
                        await host.StartAsync().ConfigureAwait(false);
                        ready.TrySetResult(host.Port);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[BackendService] host start FAILED: {ex}");
                        ready.TrySetException(ex);
                    }
                });
            }
        }

        // Sticky: if Android kills us under memory pressure, restart the service (no intent).
        return StartCommandResult.Sticky;
    }

    /// <summary>Waits for the tablet's storage, which may come a little after the app when the tablet has just been
    /// switched on: the fields and settings are there (<see cref="AgOpenWeb.Android.Services.AndroidDataRoot"/>). False
    /// when the service was stopped meanwhile; throws when the storage does not come, and the next start tries again.</summary>
    private static async Task<bool> WaitForDataFolderAsync(AndroidBackendHost host)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!AgOpenWeb.Android.Services.AndroidDataRoot.Initialize(global::Android.App.Application.Context))
        {
            lock (Gate)
            {
                if (!ReferenceEquals(_host, host)) return false;
                if (waited.Elapsed.TotalSeconds > DataFolderWaitSeconds)
                {
                    _host = null; // nothing was built on it
                    throw new System.IO.IOException($"the tablet's storage was not ready after {DataFolderWaitSeconds} s");
                }
            }
            await Task.Delay(DataFolderLookMs).ConfigureAwait(false);
        }
        if (waited.ElapsedMilliseconds >= DataFolderLookMs)
            Console.WriteLine($"[BackendService] the tablet's storage came after {waited.Elapsed.TotalSeconds:F1} s");
        lock (Gate) return ReferenceEquals(_host, host);
    }

    // NOTE: we deliberately do NOT stop the host on OnTaskRemoved (swipe-away from Recents).
    // This is an in-cab guidance host that LAN clients connect to, so it must keep serving even
    // when the local WebView Activity is dismissed — like a navigation or music app. Tying
    // shutdown to task-removal also raced badly: the Activity/WebView can outlive the removed
    // task and then retry forever against a host that was stopped but not restarted. The host
    // runs until the user answers Exit to the Back prompt (MainActivity), or force-stops the app
    // (state is saved on every Activity OnPause).

    public override void OnDestroy()
    {
        AndroidBackendHost? host;
        lock (Gate) { host = _host; _host = null; }
        if (host != null)
        {
            // Block briefly so the config + field-state save completes before the process exits.
            try { host.StopAsync().GetAwaiter().GetResult(); }
            catch (Exception ex) { Console.WriteLine($"[BackendService] host stop failed: {ex.Message}"); }
        }
        ReleaseNetworkLocks();
        base.OnDestroy();
    }

    private void AcquireNetworkLocks()
    {
        try
        {
            var wifiManager = (WifiManager?)GetSystemService(WifiService);
            if (wifiManager != null)
            {
                if (_wifiLock == null)
                {
                    // The one-argument overload is WIFI_MODE_FULL, which Android documents as
                    // non-functional. FullLowLatency (API 29+) keeps the radio out of power save
                    // while the app is in the foreground with the screen on, which the launcher
                    // guarantees; FullHighPerf is the pre-29 equivalent (and maps to it since 34).
                    var mode = OperatingSystem.IsAndroidVersionAtLeast(29) ? global::Android.Net.WifiMode.FullLowLatency : global::Android.Net.WifiMode.FullHighPerf;
                    _wifiLock = wifiManager.CreateWifiLock(mode, "AgOpenWeb:WifiLock");
                    _wifiLock?.SetReferenceCounted(false);
                    _wifiLock?.Acquire();
                }

                if (_multicastLock == null)
                {
                    _multicastLock = wifiManager.CreateMulticastLock("AgOpenWeb:MulticastLock");
                    _multicastLock?.SetReferenceCounted(false);
                    _multicastLock?.Acquire();
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[BackendService] failed to acquire Wi-Fi/multicast locks: {ex.Message}");
        }
    }

    private static void ReleaseNetworkLocks()
    {
        try
        {
            if (_wifiLock != null && _wifiLock.IsHeld)
            {
                _wifiLock.Release();
                _wifiLock = null;
            }
            if (_multicastLock != null && _multicastLock.IsHeld)
            {
                _multicastLock.Release();
                _multicastLock = null;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[BackendService] failed to release Wi-Fi/multicast locks: {ex.Message}");
        }
    }

    private Notification BuildNotification()
    {
        var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        // Fork only: the host's notification says it is Renato's fork, as the app's name does
        // (MainActivity's Label). At a sync keep the fork's.
        builder.SetContentTitle("AgOpenWeb - GeminiSteer")
            .SetContentText("Guidance host running — open the app or browse to this device on :5174")
            .SetSmallIcon(Resource.Drawable.ic_start_agopenweb)
            .SetCategory(Notification.CategoryService)
            .SetOngoing(true);
        return builder.Build();
    }

    private void CreateNotificationChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26)) return;
        var manager = (NotificationManager?)GetSystemService(NotificationService);
        if (manager == null) return;
        // Drop the old badged channel so it doesn't linger in the app's notification settings.
        manager.DeleteNotificationChannel(OldChannelId);
        var channel = new NotificationChannel(ChannelId, "AgOpenWeb - GeminiSteer host", NotificationImportance.Low)
        {
            Description = "Keeps the guidance host running in the background.",
        };
        // An ongoing foreground-service notification shouldn't put a count/dot on the launcher icon.
        channel.SetShowBadge(false);
        manager.CreateNotificationChannel(channel);
    }
}
