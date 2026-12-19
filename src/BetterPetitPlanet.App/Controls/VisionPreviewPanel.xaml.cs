using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BetterPetitPlanet.App.Controls;

public partial class VisionPreviewPanel : UserControl
{
    public VisionPreviewPanel()
    {
        InitializeComponent();
        SetResourceReference(PanelTitleProperty, "UI.Vision.PreviewDefaultTitle");
    }

    public static readonly DependencyProperty PanelTitleProperty = DependencyProperty.Register(
        nameof(PanelTitle), typeof(string), typeof(VisionPreviewPanel), new PropertyMetadata(string.Empty));

    public string PanelTitle
    {
        get => (string)GetValue(PanelTitleProperty);
        set => SetValue(PanelTitleProperty, value);
    }

    public static readonly DependencyProperty StatusStripTextProperty = DependencyProperty.Register(
        nameof(StatusStripText), typeof(string), typeof(VisionPreviewPanel), new PropertyMetadata(""));

    public string StatusStripText
    {
        get => (string)GetValue(StatusStripTextProperty);
        set => SetValue(StatusStripTextProperty, value);
    }

    public static readonly DependencyProperty ShowROIOverlayProperty = DependencyProperty.Register(
        nameof(ShowROIOverlay), typeof(bool), typeof(VisionPreviewPanel), new PropertyMetadata(true));

    public bool ShowROIOverlay
    {
        get => (bool)GetValue(ShowROIOverlayProperty);
        set => SetValue(ShowROIOverlayProperty, value);
    }

    public static readonly DependencyProperty FrameProperty = DependencyProperty.Register(
        nameof(Frame), typeof(PreviewFrame), typeof(VisionPreviewPanel), new PropertyMetadata(null));

    public PreviewFrame? Frame
    {
        get => (PreviewFrame?)GetValue(FrameProperty);
        set => SetValue(FrameProperty, value);
    }

    public static readonly DependencyProperty HasSnapshotActionProperty = DependencyProperty.Register(
        nameof(HasSnapshotAction), typeof(bool), typeof(VisionPreviewPanel), new PropertyMetadata(false));

    public bool HasSnapshotAction
    {
        get => (bool)GetValue(HasSnapshotActionProperty);
        set => SetValue(HasSnapshotActionProperty, value);
    }

    public static readonly DependencyProperty CanCaptureSnapshotProperty = DependencyProperty.Register(
        nameof(CanCaptureSnapshot), typeof(bool), typeof(VisionPreviewPanel), new PropertyMetadata(false));

    public bool CanCaptureSnapshot
    {
        get => (bool)GetValue(CanCaptureSnapshotProperty);
        set => SetValue(CanCaptureSnapshotProperty, value);
    }

    public static readonly DependencyProperty CaptureSnapshotCommandProperty = DependencyProperty.Register(
        nameof(CaptureSnapshotCommand), typeof(ICommand), typeof(VisionPreviewPanel), new PropertyMetadata(null));

    public ICommand? CaptureSnapshotCommand
    {
        get => (ICommand?)GetValue(CaptureSnapshotCommandProperty);
        set => SetValue(CaptureSnapshotCommandProperty, value);
    }
}
