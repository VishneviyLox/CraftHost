using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CraftHost.ViewModels;

namespace CraftHost.Views;

public partial class VanillaMapView : UserControl
{
    private VanillaMapViewModel? _vm;
    private bool _panning;
    private Point _panOrigin;
    private double _panStartH, _panStartV;

    public VanillaMapView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm != null) _vm.RequestCenterOn -= OnRequestCenterOn;
            _vm = DataContext as VanillaMapViewModel;
            if (_vm != null) _vm.RequestCenterOn += OnRequestCenterOn;
        };
        Unloaded += (_, _) => { if (_vm != null) _vm.RequestCenterOn -= OnRequestCenterOn; };

        MapScroll.PreviewMouseLeftButtonDown += (_, e) =>
        {
            _panning = true;
            _panOrigin = e.GetPosition(MapScroll);
            _panStartH = MapScroll.HorizontalOffset;
            _panStartV = MapScroll.VerticalOffset;
            MapScroll.CaptureMouse();
            MapScroll.Cursor = Cursors.SizeAll;
        };
        MapScroll.PreviewMouseMove += (_, e) =>
        {
            if (!_panning) return;
            Point cur = e.GetPosition(MapScroll);
            MapScroll.ScrollToHorizontalOffset(_panStartH - (cur.X - _panOrigin.X));
            MapScroll.ScrollToVerticalOffset(_panStartV - (cur.Y - _panOrigin.Y));
        };
        Action stopPan = () => { if (_panning) { _panning = false; MapScroll.ReleaseMouseCapture(); MapScroll.Cursor = Cursors.Arrow; } };
        MapScroll.PreviewMouseLeftButtonUp += (_, _) => stopPan();
        MapScroll.MouseLeave += (_, _) => stopPan();
        MapScroll.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || _vm == null) return;
            e.Handled = true;
            if (e.Delta > 0) _vm.ZoomInCommand.Execute(null); else _vm.ZoomOutCommand.Execute(null);
        };
    }

    private void OnMapMouseMove(object sender, MouseEventArgs e)
    {
        if (_vm == null) return;
        Point pos = e.GetPosition(MapCanvasGrid);
        _vm.UpdateCursorCoords(pos.X, pos.Y);
    }

    private void OnRequestCenterOn(double x, double y)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_vm == null) return;
            double scale = _vm.Zoom;
            double left = Math.Max(0, x * scale - MapScroll.ViewportWidth / 2);
            double top = Math.Max(0, y * scale - MapScroll.ViewportHeight / 2);
            MapScroll.ScrollToHorizontalOffset(left);
            MapScroll.ScrollToVerticalOffset(top);
            MapScroll.UpdateLayout();
        });
    }
}
