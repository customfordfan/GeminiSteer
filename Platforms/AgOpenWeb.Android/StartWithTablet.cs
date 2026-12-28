// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using Android.App;
using Android.Content;
using Android.Content.PM;

namespace AgOpenWeb.Android;

/// <summary>
/// The app opened by itself when the tablet is switched on (App Settings › Start with the Tablet; fork only, off by
/// definition). The choice is whether this receiver is enabled: it is disabled in the manifest, Android keeps it as set
/// over restarts and updates of the app, and while it is off nothing of the app runs when the tablet starts.
/// From Android 10 an app may open its window from the background only with "Display over other apps" allowed
/// (<see cref="Allowed"/>), which only the operator can give, in Android's own settings (<see cref="AskToAllow"/>).
/// Opened so, the app is as when its icon is tapped: no field open and AutoSteer off.
/// </summary>
[BroadcastReceiver(Name = "com.agopenweb.android.StartWithTablet", Enabled = false, Exported = false)]
// Android gives this message to one app after another, the highest priority first, and each waits for the one before it:
// without one the app came after every app of the tablet that starts by itself. 999 is the most an app may ask for.
[IntentFilter(new[] { Intent.ActionBootCompleted }, Priority = 999)]
public sealed class StartWithTablet : BroadcastReceiver
{
    /// <summary>The tablet has started (with a PIN or a pattern on it: once it is unlocked). The host first, as Android
    /// lets a receiver of this message start a foreground service whatever is on the screen; then the window, which shows
    /// that the app is starting. The host waits for the tablet's storage by itself (<see cref="BackendService"/>).</summary>
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent?.Action != Intent.ActionBootCompleted) return;
        if (!Allowed(context))
        {
            // Android would drop the window without a word and leave the host running with nothing to see it by.
            Console.WriteLine("[StartWithTablet] not opened: \"Display over other apps\" is not allowed");
            return;
        }
        try
        {
            BackendService.Start(context);
            context.StartActivity(new Intent(context, typeof(MainActivity)).AddFlags(ActivityFlags.NewTask));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[StartWithTablet] not opened: {ex.Message}");
        }
    }

    /// <summary>Whether the app opens when the tablet is switched on.</summary>
    public static bool IsOn(Context context) =>
        context.PackageManager?.GetComponentEnabledSetting(Self(context)) == ComponentEnabledState.Enabled;

    public static void Set(Context context, bool on) =>
        context.PackageManager?.SetComponentEnabledSetting(Self(context),
            on ? ComponentEnabledState.Enabled : ComponentEnabledState.Disabled, ComponentEnableOption.DontKillApp);

    /// <summary>Whether Android lets the app open its window by itself: always before Android 10.</summary>
    public static bool Allowed(Context context) =>
        !OperatingSystem.IsAndroidVersionAtLeast(29) || global::Android.Provider.Settings.CanDrawOverlays(context);

    /// <summary>Opens Android's own page where the operator allows it (from Android 11 the list of every app).</summary>
    public static void AskToAllow(Activity activity)
    {
        try
        {
            activity.StartActivity(new Intent(global::Android.Provider.Settings.ActionManageOverlayPermission,
                global::Android.Net.Uri.Parse("package:" + activity.PackageName)));
        }
        catch (ActivityNotFoundException ex)
        {
            Console.WriteLine($"[StartWithTablet] no settings page for it: {ex.Message}");
        }
    }

    private static ComponentName Self(Context context) => new(context, Java.Lang.Class.FromType(typeof(StartWithTablet)));
}
