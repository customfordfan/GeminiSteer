// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using Android.App;
using Android.Webkit;
using Java.Interop;

namespace AgOpenWeb.Android;

/// <summary>
/// A JS→native bridge added to the launcher's WebView as <c>window.agstart</c>, for App Settings › Start with the
/// Tablet (<see cref="StartWithTablet"/>; fork only). The choice is this tablet's, not the host's, so it does not go
/// through the web server: a browser on another device has no <c>window.agstart</c> and does not show it. Called on the
/// WebView's bridge thread.
/// </summary>
public sealed class WebStartBridge : Java.Lang.Object
{
    [JavascriptInterface]
    [Export("isOn")]
    public bool IsOn() => StartWithTablet.IsOn(Application.Context);

    [JavascriptInterface]
    [Export("setOn")]
    public void SetOn(bool on) => StartWithTablet.Set(Application.Context, on);

    /// <summary>Whether Android lets the app open its window by itself.</summary>
    [JavascriptInterface]
    [Export("allowed")]
    public bool Allowed() => StartWithTablet.Allowed(Application.Context);

    /// <summary>Opens Android's page where the operator allows it.</summary>
    [JavascriptInterface]
    [Export("askToAllow")]
    public void AskToAllow()
    {
        var activity = MainActivity.Instance;
        activity?.RunOnUiThread(() => StartWithTablet.AskToAllow(activity));
    }
}
