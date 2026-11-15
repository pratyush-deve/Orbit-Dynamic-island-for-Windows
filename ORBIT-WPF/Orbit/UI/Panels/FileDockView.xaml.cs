using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Orbit.Core;
using Orbit.Models;
using Orbit.Services.FileDock;
using DragEventArgs = System.Windows.DragEventArgs;
using DragDropEffects = System.Windows.DragDropEffects;
using DataObject = System.Windows.DataObject;
using DataFormats = System.Windows.DataFormats;
using PathShape = System.Windows.Shapes.Path;
using WpfButton = System.Windows.Controls.Button;
using WpfImage = System.Windows.Controls.Image;
using WpfCursors = System.Windows.Input.Cursors;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Orbit.UI.Panels;

/// <summary>
/// Interaction logic for FileDockView.xaml.
/// Implements a Material 3 Expressive semicircular file staging interface with
/// dynamic curved arrangement, bottom-boundary circular scroll indicator, drag-in preview, and native drag-out transfers.
/// </summary>
public partial class FileDockView : UserControl
{
    private const string LogCategory = "FILE_DOCK_VIEW";

    private IFileDockService? _fileDockService;
    private Point _dragStartPoint;
    private bool _isPotentialDrag;
    private FileDockItem? _dragItem;
    private DispatcherTimer? _smoothScrollTimer;
    private double _currentScrollAngle = 0.0;
    private double _targetScrollAngle = 0.0;

    public bool IsDraggingOut { get; private set; }

    public event Action? PinToggleRequested;
    public event Action? CloseRequested;
    public event Action<string[]>? FilesDropped;

    public FileDockView()
    {
        InitializeComponent();
    }

    public void Initialize(IFileDockService fileDockService)
    {
        if (_fileDockService != null)
        {
            _fileDockService.ModeChanged -= OnServiceModeChanged;
            _fileDockService.Items.CollectionChanged -= OnCollectionChanged;
        }

        _fileDockService = fileDockService;

        if (_fileDockService != null)
        {
            _fileDockService.ModeChanged += OnServiceModeChanged;
            _fileDockService.Items.CollectionChanged += OnCollectionChanged;
            UpdateUiState();
        }
    }

    private void OnServiceModeChanged(FileDockMode mode)
    {
        Dispatcher.Invoke(() =>
        {
            UpdatePinVisual(mode == FileDockMode.Pinned && (_fileDockService?.Items.Count ?? 0) > 0);
        });
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            UpdateUiState();

            if (e.Action == NotifyCollectionChangedAction.Add && (_fileDockService?.Items.Count ?? 0) > 4)
            {
                // Smoothly scroll to reveal the newly staged file at the end
                int count = _fileDockService!.Items.Count;
                _targetScrollAngle = (count - 4) * 36.0;
                StartSmoothScroll();
            }
        });
    }

    public void UpdateUiState()
    {
        int count = _fileDockService?.Items.Count ?? 0;
        TxtItemCount.Text = count.ToString();

        if (count == 0)
        {
            EmptyStateBorder.Visibility = Visibility.Visible;
            FileScrollViewer.Visibility = Visibility.Collapsed;
            _currentScrollAngle = 0.0;
            _targetScrollAngle = 0.0;
            FileDockCanvas?.Children.Clear();
            UpdateScrollIndicator(0);
        }
        else
        {
            EmptyStateBorder.Visibility = Visibility.Collapsed;
            FileScrollViewer.Visibility = Visibility.Visible;
            ArrangeFileCards();
        }

        UpdatePinVisual(_fileDockService?.CurrentMode == FileDockMode.Pinned && count > 0);
    }

    public void UpdatePinVisual(bool isPinned)
    {
        if (BtnPinToggle?.Template?.FindName("PinGlyph", BtnPinToggle) is PathShape glyph)
        {
            if (isPinned)
            {
                glyph.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC0, 0x84, 0xFC));
                glyph.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0xD5, 0xFF));
            }
            else
            {
                glyph.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x60, 0x7C, 0x3A, 0xED));
                glyph.Stroke = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0xA8, 0x55, 0xF7));
            }
        }
    }

    public void SetDragPreviewActive(bool active)
    {
        DragPreviewOverlay.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    #region Semicircular Card Layout & Dynamic Circular Scrolling

    private void ArrangeFileCards()
    {
        if (FileDockCanvas == null || _fileDockService == null) return;

        var items = _fileDockService.Items;
        int count = items.Count;
        if (count == 0)
        {
            FileDockCanvas.Children.Clear();
            UpdateScrollIndicator(0);
            return;
        }

        double cx = 160.0;
        double originY = 22.0;
        double radius = 86.0;
        double cardW = 48.0;
        double cardH = 54.0;

        SyncCardElements(items);

        if (count <= 4)
        {
            _currentScrollAngle = 0.0;
            _targetScrollAngle = 0.0;

            // Symmetric static radial distribution
            double[] angles;
            if (count == 1) angles = new[] { 90.0 };
            else if (count == 2) angles = new[] { 112.0, 68.0 };
            else if (count == 3) angles = new[] { 130.0, 90.0, 50.0 };
            else angles = new[] { 144.0, 108.0, 72.0, 36.0 };

            for (int i = 0; i < count; i++)
            {
                if (i >= FileDockCanvas.Children.Count) break;
                if (FileDockCanvas.Children[i] is FrameworkElement card)
                {
                    double rad = angles[i] * Math.PI / 180.0;
                    double bx = cx + radius * Math.Cos(rad);
                    double by = originY + radius * Math.Sin(rad);

                    Canvas.SetLeft(card, bx - cardW / 2.0);
                    Canvas.SetTop(card, by - cardH / 2.0);
                    card.Opacity = 1.0;
                    card.IsHitTestVisible = true;
                }
            }
        }
        else
        {
            // Circular carousel scrolling along the semicircular path
            double stepDeg = 36.0;
            double anchorDeg = 144.0;

            for (int i = 0; i < count; i++)
            {
                if (i >= FileDockCanvas.Children.Count) break;
                if (FileDockCanvas.Children[i] is FrameworkElement card)
                {
                    double angleDeg = anchorDeg - (i * stepDeg) + _currentScrollAngle;
                    double rad = angleDeg * Math.PI / 180.0;
                    double bx = cx + radius * Math.Cos(rad);
                    double by = originY + radius * Math.Sin(rad);

                    Canvas.SetLeft(card, bx - cardW / 2.0);
                    Canvas.SetTop(card, by - cardH / 2.0);

                    // Smooth edge falloff fade as items rotate past the boundary
                    double opacity = 1.0;
                    if (angleDeg < 25.0)
                    {
                        opacity = Math.Clamp((angleDeg - 10.0) / 15.0, 0.0, 1.0);
                    }
                    else if (angleDeg > 155.0)
                    {
                        opacity = Math.Clamp((170.0 - angleDeg) / 15.0, 0.0, 1.0);
                    }

                    card.Opacity = opacity;
                    card.IsHitTestVisible = opacity > 0.35;
                }
            }
        }

        UpdateScrollIndicator(count);
    }

    private void SyncCardElements(IList<FileDockItem> items)
    {
        while (FileDockCanvas.Children.Count < items.Count)
        {
            int index = FileDockCanvas.Children.Count;
            var item = items[index];
            var card = CreateFileCardElement(item);
            FileDockCanvas.Children.Add(card);
        }

        while (FileDockCanvas.Children.Count > items.Count)
        {
            FileDockCanvas.Children.RemoveAt(FileDockCanvas.Children.Count - 1);
        }

        for (int i = 0; i < items.Count; i++)
        {
            if (FileDockCanvas.Children[i] is FrameworkElement card && card.DataContext != items[i])
            {
                card.DataContext = items[i];
                UpdateCardContent(card, items[i]);
            }
        }
    }

    private FrameworkElement CreateFileCardElement(FileDockItem item)
    {
        var cardBorder = new Border
        {
            Width = 48,
            Height = 54,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x18, 0x2E)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x35, 0xD0, 0xBC, 0xFF)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Cursor = WpfCursors.Hand,
            DataContext = item,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1.0, 1.0),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 6,
                ShadowDepth = 2,
                Opacity = 0.30
            }
        };

        var grid = new Grid();

        // Stack content
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            Margin = new Thickness(2, 3, 2, 2)
        };

        // File icon or thumbnail
        var iconGrid = new Grid { Width = 22, Height = 22, HorizontalAlignment = WpfHorizontalAlignment.Center };
        var iconImg = new WpfImage
        {
            Source = item.Icon,
            Width = 20,
            Height = 20,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
        iconGrid.Children.Add(iconImg);

        var fallbackGlyph = new PathShape
        {
            Data = Geometry.Parse("M 2,4 C 2,3 3,2 4,2 L 8,2 L 10,4 L 18,4 C 19,4 20,5 20,6 L 20,16 C 20,17 19,18 18,18 L 4,18 C 3,18 2,17 2,16 Z"),
            Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x35, 0xA8, 0x55, 0xF7)),
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xBC, 0xFF)),
            StrokeThickness = 1.0,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = item.Icon == null ? Visibility.Visible : Visibility.Collapsed
        };
        iconGrid.Children.Add(fallbackGlyph);
        stack.Children.Add(iconGrid);

        // Filename
        var txtName = new TextBlock
        {
            Text = item.FileName,
            FontFamily = new WpfFontFamily("Segoe UI, Inter"),
            FontSize = 7.0,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF3, 0xE8, 0xFF)),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap,
            Height = 18,
            Margin = new Thickness(1, 1, 1, 0)
        };
        stack.Children.Add(txtName);

        // File size
        var txtSize = new TextBlock
        {
            Text = item.FileSizeFormatted,
            FontFamily = new WpfFontFamily("Segoe UI, Inter"),
            FontSize = 6.0,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x94, 0xA3, 0xB8)),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(1, 0, 1, 0)
        };
        stack.Children.Add(txtSize);

        grid.Children.Add(stack);

        // Remove card button (top right)
        var btnRemove = new WpfButton
        {
            Width = 13,
            Height = 13,
            HorizontalAlignment = WpfHorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 1, 0),
            Background = WpfBrushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = WpfCursors.Hand,
            ToolTip = "Remove from staging",
            Tag = item,
            Opacity = 0.0 // Appears on card hover
        };

        var rmBorder = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x80, 0x35, 0x18, 0x48)),
            CornerRadius = new CornerRadius(3)
        };
        var rmGlyph = new PathShape
        {
            Data = Geometry.Parse("M 3,3 L 9,9 M 9,3 L 3,9"),
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD8, 0xB4, 0xFE)),
            StrokeThickness = 1.1,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 6,
            Height = 6,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        rmBorder.Child = rmGlyph;
        btnRemove.Content = rmBorder;
        btnRemove.Click += OnRemoveCardClicked;
        grid.Children.Add(btnRemove);

        cardBorder.Child = grid;

        // Interaction handlers
        cardBorder.PreviewMouseLeftButtonDown += OnCardPreviewMouseLeftButtonDown;
        cardBorder.PreviewMouseMove += OnCardPreviewMouseMove;

        cardBorder.MouseEnter += (s, e) =>
        {
            cardBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x28, 0x1F, 0x3B));
            cardBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD0, 0xBC, 0xFF));
            if (cardBorder.RenderTransform is ScaleTransform st)
            {
                st.ScaleX = 1.05;
                st.ScaleY = 1.05;
            }
            btnRemove.Opacity = 1.0;
        };

        cardBorder.MouseLeave += (s, e) =>
        {
            cardBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x18, 0x2E));
            cardBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x35, 0xD0, 0xBC, 0xFF));
            if (cardBorder.RenderTransform is ScaleTransform st)
            {
                st.ScaleX = 1.0;
                st.ScaleY = 1.0;
            }
            btnRemove.Opacity = 0.0;
        };

        return cardBorder;
    }

    private void UpdateCardContent(FrameworkElement card, FileDockItem item)
    {
        if (card is Border b && b.Child is Grid g)
        {
            foreach (var child in g.Children)
            {
                if (child is StackPanel sp)
                {
                    if (sp.Children.Count >= 3)
                    {
                        if (sp.Children[0] is Grid ig && ig.Children.Count >= 2)
                        {
                            if (ig.Children[0] is WpfImage img) img.Source = item.Icon;
                            if (ig.Children[1] is PathShape p) p.Visibility = item.Icon == null ? Visibility.Visible : Visibility.Collapsed;
                        }
                        if (sp.Children[1] is TextBlock nameBlock) nameBlock.Text = item.FileName;
                        if (sp.Children[2] is TextBlock sizeBlock) sizeBlock.Text = item.FileSizeFormatted;
                    }
                }
                else if (child is WpfButton btn)
                {
                    btn.Tag = item;
                }
            }
        }
    }

    #endregion

    #region Bottom Semicircular Scroll Indicator (Following Parent UI Boundary Shape)

    private Point GetTrackPoint(double t)
    {
        double u = 1.0 - t;
        double tt = t * t;
        double uu = u * u;
        double uuu = uu * u;
        double ttt = tt * t;

        // Cubic Bezier curve matching parent UI bottom contour: P0=(85, 148), P1=(115, 166), P2=(205, 166), P3=(235, 148)
        double x = uuu * 85.0 + 3 * uu * t * 115.0 + 3 * u * tt * 205.0 + ttt * 235.0;
        double y = uuu * 148.0 + 3 * uu * t * 166.0 + 3 * u * tt * 166.0 + ttt * 148.0;
        return new Point(x, y);
    }

    private void UpdateScrollIndicator(int count)
    {
        if (ScrollTrackPath == null || ScrollThumbPath == null) return;

        if (count <= 4)
        {
            ScrollTrackPath.Visibility = Visibility.Collapsed;
            ScrollThumbPath.Visibility = Visibility.Collapsed;
            return;
        }

        ScrollTrackPath.Visibility = Visibility.Visible;
        ScrollThumbPath.Visibility = Visibility.Visible;

        double maxScroll = (count - 4) * 36.0;
        double p = maxScroll > 0 ? Math.Clamp(_currentScrollAngle / maxScroll, 0.0, 1.0) : 0.0;

        double dt = Math.Clamp(4.0 / count, 0.18, 0.35);
        double t0 = p * (1.0 - dt);
        double t1 = t0 + dt;

        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            var ptStart = GetTrackPoint(t0);
            ctx.BeginFigure(ptStart, isFilled: false, isClosed: false);
            const int steps = 8;
            for (int s = 1; s <= steps; s++)
            {
                double t = t0 + (t1 - t0) * (s / (double)steps);
                ctx.LineTo(GetTrackPoint(t), isStroked: true, isSmoothJoin: true);
            }
        }
        geom.Freeze();
        ScrollThumbPath.Data = geom;
    }

    #endregion

    #region Smooth Circular Mouse Wheel Scrolling

    private void OnFileScrollViewerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        int count = _fileDockService?.Items.Count ?? 0;
        if (count <= 4) return;

        double maxScroll = (count - 4) * 36.0;
        double delta = -e.Delta * 0.15;
        _targetScrollAngle = Math.Clamp(_targetScrollAngle + delta, 0, maxScroll);

        StartSmoothScroll();
        e.Handled = true;
    }

    private void StartSmoothScroll()
    {
        if (_smoothScrollTimer == null)
        {
            _smoothScrollTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _smoothScrollTimer.Tick += OnSmoothScrollTick;
        }

        if (!_smoothScrollTimer.IsEnabled)
        {
            _smoothScrollTimer.Start();
        }
    }

    private void OnSmoothScrollTick(object? sender, EventArgs e)
    {
        double diff = _targetScrollAngle - _currentScrollAngle;

        if (Math.Abs(diff) < 0.2)
        {
            _currentScrollAngle = _targetScrollAngle;
            _smoothScrollTimer?.Stop();
            ArrangeFileCards();
            return;
        }

        _currentScrollAngle += diff * 0.25;
        ArrangeFileCards();
    }

    #endregion

    #region Drag Out (From File Dock to Windows Explorer / Applications)

    private void OnCardPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement elem && elem.DataContext is FileDockItem item)
        {
            _dragStartPoint = e.GetPosition(this);
            _dragItem = item;
            _isPotentialDrag = true;
        }
    }

    private void OnCardPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPotentialDrag || _dragItem == null || e.LeftButton != MouseButtonState.Pressed)
        {
            _isPotentialDrag = false;
            return;
        }

        var currentPoint = e.GetPosition(this);
        var diff = _dragStartPoint - currentPoint;

        if (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
        {
            _isPotentialDrag = false;
            var item = _dragItem;
            _dragItem = null;
            InitiateDragOut(item, sender as FrameworkElement);
        }
    }

    private void InitiateDragOut(FileDockItem item, FrameworkElement? sourceElement)
    {
        if (string.IsNullOrWhiteSpace(item.FilePath)) return;

        try
        {
            IsDraggingOut = true;
            SetDragPreviewActive(false);
            OrbitLogger.Info(LogCategory, $"Initiating drag-out for staged file: '{item.FileName}'");

            var dataObject = new DataObject();
            dataObject.SetData(DataFormats.FileDrop, new[] { item.FilePath });

            DragDropEffects result;
            if (sourceElement != null)
            {
                result = DragDrop.DoDragDrop(sourceElement, dataObject, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            }
            else
            {
                result = DragDrop.DoDragDrop(this, dataObject, DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link);
            }

            OrbitLogger.Info(LogCategory, $"Drag-out completed for '{item.FileName}'. Result={result}");

            if (result != DragDropEffects.None)
            {
                _fileDockService?.RemoveFile(item);
                OrbitLogger.Info(LogCategory, $"Auto-removed dropped file from File Dock: '{item.FileName}'");
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Error during drag-out: {ex.Message}");
        }
        finally
        {
            IsDraggingOut = false;
            _dragItem = null;
            SetDragPreviewActive(false);
        }
    }

    #endregion

    #region Drag In and Drop Operations

    private void OnFileDockDragOver(object sender, DragEventArgs e)
    {
        if (IsDraggingOut)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            SetDragPreviewActive(true);
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnFileDockDragLeave(object sender, DragEventArgs e)
    {
        if (IsDraggingOut)
        {
            SetDragPreviewActive(false);
            return;
        }

        var pos = e.GetPosition(this);
        if (pos.X < 0 || pos.Y < 0 || pos.X > ActualWidth || pos.Y > ActualHeight)
        {
            SetDragPreviewActive(false);
        }
    }

    private void OnFileDockDrop(object sender, DragEventArgs e)
    {
        SetDragPreviewActive(false);

        if (IsDraggingOut)
        {
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                _fileDockService?.AddFiles(files);
                FilesDropped?.Invoke(files);
                e.Handled = true;
            }
        }
    }

    #endregion

    #region Card Removal & Header Controls

    private void OnRemoveCardClicked(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement elem && elem.Tag is FileDockItem item)
        {
            _fileDockService?.RemoveFile(item);
        }
    }

    private void OnPinToggleClicked(object sender, RoutedEventArgs e)
    {
        PinToggleRequested?.Invoke();
    }

    private void OnCloseDockPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OrbitLogger.Info(LogCategory, "Close FAB preview click received in FileDock.");
        CloseRequested?.Invoke();
    }

    private void OnCloseDockClicked(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OrbitLogger.Info(LogCategory, "Close FAB click received in FileDock.");
        CloseRequested?.Invoke();
    }

    #endregion
}
