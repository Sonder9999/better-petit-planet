using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Controls.Primitives;

namespace BetterPetitPlanet.View.Controls;

public sealed class StarseaPreviewViewport : Panel
{
    private const double LineScroll = 16;
    private const double WheelScroll = 48;

    // The themed scrollbar overlays the preview without taking width from its content.
    private readonly ScrollBar _scrollBar = new()
    {
        Orientation = Orientation.Vertical,
        Focusable = false,
        SmallChange = LineScroll,
        Visibility = Visibility.Collapsed,
    };

    private UIElement? PreviewContent => InternalChildren.Count > 1 ? InternalChildren[1] : null;

    public StarseaPreviewViewport()
    {
        ClipToBounds = true;
        Focusable = true;
        SetZIndex(_scrollBar, 1);
        Children.Add(_scrollBar);
        _scrollBar.ValueChanged += (_, _) => InvalidateArrange();
        AddHandler(FrameworkElement.RequestBringIntoViewEvent,
            new RequestBringIntoViewEventHandler(OnRequestBringIntoView));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (PreviewContent is not { } content)
            return default;

        content.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        var desired = content.DesiredSize;
        return new Size(desired.Width, Math.Min(desired.Height, availableSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (PreviewContent is not { } content)
            return finalSize;

        _scrollBar.Maximum = Math.Max(0, content.DesiredSize.Height - finalSize.Height);
        _scrollBar.ViewportSize = finalSize.Height;
        _scrollBar.LargeChange = finalSize.Height;
        _scrollBar.Visibility = _scrollBar.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_scrollBar.Visibility == Visibility.Visible)
        {
            _scrollBar.Measure(finalSize);
            double width = _scrollBar.DesiredSize.Width;
            _scrollBar.Arrange(new Rect(finalSize.Width - width, 0, width, finalSize.Height));
        }

        content.Arrange(new Rect(0, -_scrollBar.Value, finalSize.Width,
            Math.Max(finalSize.Height, content.DesiredSize.Height)));
        return finalSize;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled || e.Delta == 0)
            return;

        _scrollBar.Value -= Math.Sign(e.Delta) * WheelScroll;
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var modifiers = e.KeyboardDevice.Modifiers;
        if (e.Handled || modifiers.HasFlag(ModifierKeys.Alt))
            return;

        FocusNavigationDirection? direction = e.Key switch
        {
            Key.Up => FocusNavigationDirection.Up,
            Key.Down => FocusNavigationDirection.Down,
            Key.Left => FocusNavigationDirection.Left,
            Key.Right => FocusNavigationDirection.Right,
            _ => null,
        };
        FrameworkElement? next = null;
        if (direction is { } arrow && e.OriginalSource is UIElement source && source != this)
        {
            next = source.PredictFocus(arrow) as FrameworkElement;
            if (FocusWithinViewport(next))
            {
                e.Handled = true;
                return;
            }
        }

        switch (e.Key)
        {
            case Key.Up: _scrollBar.Value -= LineScroll; break;
            case Key.Down: _scrollBar.Value += LineScroll; break;
            case Key.PageUp: _scrollBar.Value -= _scrollBar.ViewportSize; break;
            case Key.PageDown: _scrollBar.Value += _scrollBar.ViewportSize; break;
            case Key.Home when modifiers.HasFlag(ModifierKeys.Control): _scrollBar.Value = 0; break;
            case Key.End when modifiers.HasFlag(ModifierKeys.Control): _scrollBar.Value = _scrollBar.Maximum; break;
            case Key.Left:
            case Key.Right:
            case Key.Home:
            case Key.End:
                break;
            default: return;
        }
        e.Handled = true;
        if (next is not null)
        {
            UpdateLayout();
            FocusWithinViewport(next);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Focus())
            e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    private bool FocusWithinViewport(FrameworkElement? element)
    {
        if (element is null || !IsAncestorOf(element))
            return false;

        var bounds = element.TransformToAncestor(this).TransformBounds(new Rect(element.RenderSize));
        return bounds.IntersectsWith(new Rect(RenderSize)) && element.Focus();
    }

    private void OnRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        if (e.TargetObject is not FrameworkElement target || target == this || !IsAncestorOf(target))
            return;

        var bounds = e.TargetRect.IsEmpty ? new Rect(target.RenderSize) : e.TargetRect;
        bounds = target.TransformToAncestor(this).TransformBounds(bounds);
        if (bounds.Top < 0)
            _scrollBar.Value += bounds.Top;
        else if (bounds.Bottom > ActualHeight)
            _scrollBar.Value += Math.Min(bounds.Top, bounds.Bottom - ActualHeight);
        else
            return;

        e.Handled = true;
        BringIntoView(new Rect(0, Math.Clamp(bounds.Top, 0, ActualHeight), bounds.Width,
            Math.Min(bounds.Height, ActualHeight)));
    }
}
