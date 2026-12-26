// Klemme15: open-source BMW diagnostics
// Copyright (C) 2026 Kindric Castro
//
// SPDX-License-Identifier: GPL-3.0-or-later

using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Hardware.Usb;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Media;
using Klemme15.App;
using Klemme15.App.Services;

namespace Klemme15.Droid;

[Activity(
    Label = "Klemme15",
    Theme = "@style/Klemme15Theme",
    Icon = "@mipmap/icon",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ScreenOrientation = ScreenOrientation.SensorLandscape,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden)]
// Plugging in a K+DCAN cable offers Klemme15, and choosing it grants access to the cable without a further question.
[IntentFilter([UsbManager.ActionUsbDeviceAttached])]
[MetaData(UsbManager.ActionUsbDeviceAttached, Resource = "@xml/device_filter")]
public class MainActivity : AvaloniaMainActivity<App.App>
{
    /// <summary>The desktop layout needs about this many pixels across; narrower screens show it scaled down.</summary>
    private const double LayoutWidth = 1100;

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        UsbCables.Install();
        App.App.ExitSingleView = () => FinishAffinity();
        App.App.WrapSingleView = view =>
        {
            var fit = new LayoutTransformControl { Child = view };
            fit.SizeChanged += (_, e) =>
            {
                var scale = Math.Min(1.0, e.NewSize.Width / LayoutWidth);
                if (fit.LayoutTransform is not ScaleTransform t || Math.Abs(t.ScaleX - scale) > 0.001)
                    fit.LayoutTransform = new ScaleTransform(scale, scale);
            };
            return fit;
        };
        return base.CustomizeAppBuilder(builder).With(AppFonts.Options).LogToTrace();
    }

    protected override void OnCreate(Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // A diagnosis or a 13-minute bleed must not stop because the screen went off.
        Window?.AddFlags(WindowManagerFlags.KeepScreenOn);
    }
}
