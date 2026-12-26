// Klemme15: open-source BMW diagnostics
// Copyright (C) 2026 Kindric Castro
//
// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace Klemme15.App.Views;

public partial class MainView : UserControl
{
    /// <summary>Below this height the navigation rail shows icons only, so all pages fit without scrolling.</summary>
    private const double CompactRailHeight = 860;

    public MainView()
    {
        InitializeComponent();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty) Rail.Classes.Set("compact", Bounds.Height < CompactRailHeight);
        };
    }

    private readonly Stack<Control> _dialogs = new();

    /// <summary>Shows a dialog above the app (used where there are no separate windows, i.e. Android).</summary>
    internal void PushDialog(Control content)
    {
        var card = new Border
        {
            Child = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            MaxWidth = 760,
            Margin = new Thickness(16),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("RaisedBrush"));
        _dialogs.Push(card);
        DialogLayer.Child = card;
        DialogLayer.IsVisible = true;
    }

    /// <summary>Closes the top dialog and shows the one under it, if any.</summary>
    internal void PopDialog()
    {
        if (_dialogs.Count > 0) _dialogs.Pop();
        DialogLayer.Child = _dialogs.Count > 0 ? _dialogs.Peek() : null;
        DialogLayer.IsVisible = _dialogs.Count > 0;
    }

    internal bool HasDialog => _dialogs.Count > 0;
}
