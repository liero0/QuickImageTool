using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace QuickImageTool
{
    public class MainForm : Form
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("shell32.dll", CharSet = CharSet.Auto)]
        private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[] phiconLarge, IntPtr[] phiconSmall, uint nIcons);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        private sealed class BufferedPictureBox : PictureBox
        {
            public BufferedPictureBox()
            {
                this.DoubleBuffered = true;
                this.SetStyle(
                    ControlStyles.AllPaintingInWmPaint |
                    ControlStyles.UserPaint |
                    ControlStyles.OptimizedDoubleBuffer,
                    true);
                this.UpdateStyles();
            }
        }

        private const int MaxUndoSteps = 10;

        private enum IconKind
        {
            New,
            Open,
            Save,
            Copy,
            Paste,
            Undo,
            Capture,
            Scale75,
            Fit
        }

        private struct ViewState
        {
            public bool FitToWindow;
            public double ZoomFactor;
            public Point ScrollPos;

            public ViewState(bool fitToWindow, double zoomFactor, Point scrollPos)
            {
                FitToWindow = fitToWindow;
                ZoomFactor = zoomFactor;
                ScrollPos = scrollPos;
            }
        }

        // Core Image & Bounded Undo Stacks
        private Bitmap currentImage;
        private Bitmap scaledDisplayCache;
        private bool displayCacheDirty = true;
        private List<Bitmap> undoList = new List<Bitmap>();
        private List<ViewState> viewUndoList = new List<ViewState>();
        private List<Image> toolbarIcons = new List<Image>();
        private ToolTip buttonToolTip;
        private string lastActionStatus = "Ready.";

        // UI Controls
        private Panel toolPanel;
        private BufferedPictureBox canvas;
        private Panel canvasContainer;
        private Label lblStatus;

        // Tool Mode (Crop is default, Draw is secondary)
        private enum ToolMode { Draw, Crop }
        private ToolMode currentMode = ToolMode.Crop;
        private RadioButton rbDraw;
        private RadioButton rbCrop;

        // Drawing Controls
        private Button btnColor;
        private NumericUpDown numBrushSize;
        private Color drawColor = Color.Red;

        // Resize Controls (up to 50,000 px, aspect ratio locked, Enter resizes)
        private NumericUpDown numWidth;
        private NumericUpDown numHeight;
        private bool isUpdatingDimensions = false;
        private double aspectRatio = 1.0;

        // Zoom Controls
        private TrackBar tbZoom;
        private Label lblZoom;
        private Button btnFit;
        private bool fitToWindow = true;
        private double zoomFactor = 1.0;
        private bool isUpdatingZoomSlider = false;

        // Mouse Interaction State
        private bool isPanning = false;
        private Point panStartScreenPos;
        private int panStartScrollX;
        private int panStartScrollY;
        private bool didPanMove = false;
        private int lastPanMoveTick = 0;

        private bool isDrawing = false;
        private Point lastImagePos;
        private Graphics activeDrawGraphics;
        private Pen activeDrawPen;

        private bool isCroppingDrag = false;
        private bool didCropDragMove = false;
        private Point leftDownScreenPos;
        private Point cropStartImagePos;
        private Rectangle cropImageRect = Rectangle.Empty;

        public MainForm()
        {
            InitializeUI();
            LoadStartupScreenOrBlank();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            EndActiveStroke();
            ClearDisplayCache();
            foreach (Image img in toolbarIcons)
            {
                try { img.Dispose(); } catch { }
            }
            toolbarIcons.Clear();
            if (buttonToolTip != null)
            {
                try { buttonToolTip.Dispose(); } catch { }
            }
            base.OnFormClosed(e);
        }

        private void ClearDisplayCache()
        {
            if (scaledDisplayCache != null)
            {
                try { scaledDisplayCache.Dispose(); } catch { }
                scaledDisplayCache = null;
            }
            displayCacheDirty = true;
        }

        private void EndActiveStroke()
        {
            isDrawing = false;
            if (activeDrawPen != null)
            {
                try { activeDrawPen.Dispose(); } catch { }
                activeDrawPen = null;
            }
            if (activeDrawGraphics != null)
            {
                try { activeDrawGraphics.Dispose(); } catch { }
                activeDrawGraphics = null;
            }
        }

        private Icon LoadApplicationIcon()
        {
            try
            {
                Icon selfIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (selfIcon != null)
                {
                    return selfIcon;
                }
            }
            catch { }

            string[] fallbacks = {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mspaint.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shell32.dll")
            };
            int[] indices = { 0, 141 };

            for (int i = 0; i < fallbacks.Length; i++)
            {
                try
                {
                    if (!File.Exists(fallbacks[i])) continue;
                    IntPtr[] large = new IntPtr[1];
                    IntPtr[] small = new IntPtr[1];
                    if (ExtractIconEx(fallbacks[i], indices[i], large, small, 1) > 0)
                    {
                        IntPtr chosen = (small[0] != IntPtr.Zero) ? small[0] : large[0];
                        if (chosen != IntPtr.Zero)
                        {
                            Icon cloned = (Icon)Icon.FromHandle(chosen).Clone();
                            if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                            if (small[0] != IntPtr.Zero) DestroyIcon(small[0]);
                            return cloned;
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        private void LoadStartupScreenOrBlank()
        {
            Bitmap screenBmp = CaptureAllScreens();
            if (IsBitmapValid(screenBmp))
            {
                using (screenBmp)
                {
                    ClearHistory();
                    SetImage(screenBmp, false, "Captured all screens on startup.");
                }
            }
            else
            {
                CreateBlankImage(800, 600);
            }
        }

        private void RetakeScreenshot()
        {
            FormWindowState prevState = this.WindowState;
            EndActiveStroke();

            this.WindowState = FormWindowState.Minimized;
            this.Refresh();
            Application.DoEvents();
            Thread.Sleep(250);
            Application.DoEvents();

            Bitmap shot = CaptureAllScreens();

            this.WindowState = (prevState == FormWindowState.Minimized) ? FormWindowState.Maximized : prevState;
            this.Activate();
            Application.DoEvents();

            if (IsBitmapValid(shot))
            {
                using (shot)
                {
                    SetImage(shot, true, "Captured new screenshot.", true);
                }
            }
            else
            {
                lastActionStatus = "Screenshot capture failed.";
                UpdateStatusBar();
            }
        }

        private Bitmap CaptureAllScreens()
        {
            try
            {
                Rectangle bounds = SystemInformation.VirtualScreen;
                foreach (Screen scr in Screen.AllScreens)
                {
                    bounds = (bounds.Width <= 0 || bounds.Height <= 0)
                        ? scr.Bounds
                        : Rectangle.Union(bounds, scr.Bounds);
                }

                if (bounds.Width <= 0 || bounds.Height <= 0)
                {
                    bounds = Screen.PrimaryScreen.Bounds;
                }

                Bitmap shot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(shot))
                {
                    g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
                }
                return shot;
            }
            catch
            {
                return null;
            }
        }

        private Bitmap CreateStandardIcon(IconKind kind)
        {
            Bitmap bmp = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (Pen darkPen = new Pen(Color.FromArgb(40, 40, 45), 1.4f))
                using (Pen accentPen = new Pen(Color.FromArgb(24, 96, 168), 1.5f))
                using (SolidBrush paperBrush = new SolidBrush(Color.White))
                using (SolidBrush folderBrush = new SolidBrush(Color.FromArgb(240, 196, 82)))
                using (SolidBrush accentBrush = new SolidBrush(Color.FromArgb(24, 96, 168)))
                using (SolidBrush greenBrush = new SolidBrush(Color.FromArgb(34, 139, 34)))
                {
                    switch (kind)
                    {
                        case IconKind.New:
                            Point[] page = {
                                new Point(3, 1), new Point(9, 1), new Point(12, 4),
                                new Point(12, 14), new Point(3, 14)
                            };
                            g.FillPolygon(paperBrush, page);
                            g.DrawPolygon(darkPen, page);
                            g.DrawLine(darkPen, 9, 1, 9, 4);
                            g.DrawLine(darkPen, 9, 4, 12, 4);
                            g.FillEllipse(greenBrush, 8, 8, 7, 7);
                            using (Pen plusPen = new Pen(Color.White, 1.4f))
                            {
                                g.DrawLine(plusPen, 11.5f, 9.5f, 11.5f, 13.5f);
                                g.DrawLine(plusPen, 9.5f, 11.5f, 13.5f, 11.5f);
                            }
                            break;

                        case IconKind.Open:
                            g.FillRectangle(folderBrush, 1, 5, 13, 9);
                            g.DrawRectangle(darkPen, 1, 5, 13, 9);
                            g.FillPolygon(folderBrush, new[] {
                                new Point(1, 5), new Point(1, 3), new Point(6, 3), new Point(8, 5)
                            });
                            g.DrawPolygon(darkPen, new[] {
                                new Point(1, 5), new Point(1, 3), new Point(6, 3), new Point(8, 5)
                            });
                            break;

                        case IconKind.Save:
                            g.FillRectangle(accentBrush, 2, 2, 12, 12);
                            g.DrawRectangle(darkPen, 2, 2, 12, 12);
                            g.FillRectangle(paperBrush, 4, 2, 8, 5);
                            g.DrawRectangle(darkPen, 4, 2, 8, 5);
                            g.FillRectangle(paperBrush, 4, 9, 8, 5);
                            break;

                        case IconKind.Copy:
                            g.FillRectangle(paperBrush, 5, 4, 8, 10);
                            g.DrawRectangle(darkPen, 5, 4, 8, 10);
                            g.FillRectangle(paperBrush, 2, 1, 8, 10);
                            g.DrawRectangle(darkPen, 2, 1, 8, 10);
                            break;

                        case IconKind.Paste:
                            g.FillRectangle(folderBrush, 3, 3, 10, 11);
                            g.DrawRectangle(darkPen, 3, 3, 10, 11);
                            g.FillRectangle(paperBrush, 5, 1, 6, 3);
                            g.DrawRectangle(darkPen, 5, 1, 6, 3);
                            g.FillRectangle(paperBrush, 5, 6, 6, 6);
                            break;

                        case IconKind.Undo:
                            using (Pen undoPen = new Pen(Color.FromArgb(24, 96, 168), 1.6f))
                            {
                                g.DrawArc(undoPen, 4, 5, 9, 8, 270, 220);
                                g.DrawLine(undoPen, 2, 5, 6, 2);
                                g.DrawLine(undoPen, 2, 5, 6, 8);
                            }
                            break;

                        case IconKind.Capture:
                            g.FillRectangle(darkPen.Brush, 1, 4, 14, 10);
                            g.FillRectangle(accentBrush, 4, 2, 4, 2);
                            g.FillEllipse(paperBrush, 5, 6, 6, 6);
                            g.DrawEllipse(accentPen, 5, 6, 6, 6);
                            break;

                        case IconKind.Scale75:
                            g.DrawRectangle(accentPen, 2, 2, 12, 12);
                            g.FillRectangle(accentBrush, 2, 5, 9, 9);
                            break;

                        case IconKind.Fit:
                            g.DrawLine(accentPen, 2, 5, 2, 2);
                            g.DrawLine(accentPen, 2, 2, 5, 2);
                            g.DrawLine(accentPen, 11, 2, 14, 2);
                            g.DrawLine(accentPen, 14, 2, 14, 5);
                            g.DrawLine(accentPen, 2, 11, 2, 14);
                            g.DrawLine(accentPen, 2, 14, 5, 14);
                            g.DrawLine(accentPen, 14, 11, 14, 14);
                            g.DrawLine(accentPen, 14, 14, 11, 14);
                            g.DrawRectangle(darkPen, 5, 5, 6, 6);
                            break;
                    }
                }
            }

            toolbarIcons.Add(bmp);
            return bmp;
        }

        private int MeasureLabelWidth(string text, Font font, int extra = 8)
        {
            return TextRenderer.MeasureText(text, font).Width + extra;
        }

        private void InitializeUI()
        {
            this.Text = "Quick Image Editor & Resizer";
            this.Size = new Size(1240, 760);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.WindowState = FormWindowState.Maximized;
            this.KeyPreview = true;

            Icon appIcon = LoadApplicationIcon();
            if (appIcon != null)
            {
                this.Icon = appIcon;
            }

            buttonToolTip = new ToolTip();

            // --- Flat, Compact Single-Row Top Tool Panel ---
            toolPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 44,
                BackColor = SystemColors.ControlLight,
                Padding = new Padding(6, 4, 6, 4)
            };

            Font uiFont = toolPanel.Font;
            int x = 8;
            int yCtrl = 9;
            int yText = 13;

            // 0. Compact Icon-Only File, Clipboard, Undo & Capture Buttons
            CreateButton("", "New Blank Image (Ctrl+N)", IconKind.New, x, yCtrl - 1, 26, 26, (s, e) => CreateBlankImage(800, 600));
            x += 29;
            CreateButton("", "Open Image (Ctrl+O)", IconKind.Open, x, yCtrl - 1, 26, 26, (s, e) => OpenImage());
            x += 29;
            CreateButton("", "Save Image (Ctrl+S)", IconKind.Save, x, yCtrl - 1, 26, 26, (s, e) => SaveImage());
            x += 29;
            CreateButton("", "Copy Selection or Image (Ctrl+C)", IconKind.Copy, x, yCtrl - 1, 26, 26, (s, e) => CopyToClipboard());
            x += 29;
            CreateButton("", "Paste from Clipboard (Ctrl+V)", IconKind.Paste, x, yCtrl - 1, 26, 26, (s, e) => PasteFromClipboard());
            x += 29;
            CreateButton("", "Undo (Ctrl+Z)", IconKind.Undo, x, yCtrl - 1, 26, 26, (s, e) => Undo());
            x += 29;
            CreateButton("", "Take Screenshot (Ctrl+Enter)", IconKind.Capture, x, yCtrl - 1, 26, 26, (s, e) => RetakeScreenshot());
            x += 34;

            AddSeparator(x - 4);
            x += 4;

            // 1. Mode Selection
            int rbCropW = MeasureLabelWidth("Crop", uiFont, 28);
            rbCrop = new RadioButton { Text = "Crop", Location = new Point(x, yText - 2), Width = rbCropW, Height = 22, Checked = true };
            rbCrop.CheckedChanged += (s, e) => { if (rbCrop.Checked) SetMode(ToolMode.Crop); };
            buttonToolTip.SetToolTip(rbCrop, "Crop / Select Mode (C) — Ctrl+Y crops selection");
            toolPanel.Controls.Add(rbCrop);
            x += rbCropW + 6;

            int rbDrawW = MeasureLabelWidth("Draw", uiFont, 28);
            rbDraw = new RadioButton { Text = "Draw", Location = new Point(x, yText - 2), Width = rbDrawW, Height = 22, Checked = false };
            rbDraw.CheckedChanged += (s, e) => { if (rbDraw.Checked) SetMode(ToolMode.Draw); };
            buttonToolTip.SetToolTip(rbDraw, "Draw Mode (D)");
            toolPanel.Controls.Add(rbDraw);
            x += rbDrawW + 10;

            int colorW = Math.Max(56, MeasureLabelWidth("Color", uiFont, 16));
            btnColor = CreateButton("Color", "Pick Brush Color", null, x, yCtrl - 1, colorW, 26, (s, e) => PickColor());
            btnColor.BackColor = drawColor;
            btnColor.ForeColor = Color.White;
            x += colorW + 10;

            int sizeLblW = MeasureLabelWidth("Size:", uiFont, 6);
            Label lblSize = new Label { Text = "Size:", Location = new Point(x, yText), Width = sizeLblW, Height = 18, AutoSize = false };
            numBrushSize = new NumericUpDown { Location = new Point(x + sizeLblW + 3, yCtrl), Width = 48, Minimum = 1, Maximum = 50, Value = 4 };
            numBrushSize.KeyDown += EscClose_KeyDown;
            toolPanel.Controls.Add(lblSize);
            toolPanel.Controls.Add(numBrushSize);
            x += sizeLblW + 59;

            AddSeparator(x - 4);
            x += 4;

            // 2. Aspect-Ratio Resize (Enter in box resizes) + 75% Scale Button
            int wLblW = MeasureLabelWidth("W:", uiFont, 6);
            Label lblW = new Label { Text = "W:", Location = new Point(x, yText), Width = wLblW, Height = 18, AutoSize = false };
            numWidth = new NumericUpDown { Location = new Point(x + wLblW + 3, yCtrl), Width = 72, Minimum = 16, Maximum = 50000 };
            numWidth.ValueChanged += NumWidth_ValueChanged;
            numWidth.KeyDown += DimensionBox_KeyDown;
            toolPanel.Controls.Add(lblW);
            toolPanel.Controls.Add(numWidth);
            x += wLblW + 81;

            int hLblW = MeasureLabelWidth("H:", uiFont, 6);
            Label lblH = new Label { Text = "H:", Location = new Point(x, yText), Width = hLblW, Height = 18, AutoSize = false };
            numHeight = new NumericUpDown { Location = new Point(x + hLblW + 3, yCtrl), Width = 72, Minimum = 16, Maximum = 50000 };
            numHeight.ValueChanged += NumHeight_ValueChanged;
            numHeight.KeyDown += DimensionBox_KeyDown;
            toolPanel.Controls.Add(lblH);
            toolPanel.Controls.Add(numHeight);
            x += hLblW + 81;

            int scale75W = Math.Max(62, MeasureLabelWidth("75%", uiFont, 34));
            CreateButton("75%", "Scale to 75% (S)", IconKind.Scale75, x, yCtrl - 1, scale75W, 26, (s, e) => ScaleByFactor(0.75));
            x += scale75W + 10;

            AddSeparator(x - 4);
            x += 4;

            // 3. Zoom Label, Slider & Fit-to-Window Button
            int zoomLblW = MeasureLabelWidth("Zoom:", uiFont, 8);
            lblZoom = new Label { Text = "Zoom:", Location = new Point(x, yText), Width = zoomLblW, Height = 18, AutoSize = false };
            toolPanel.Controls.Add(lblZoom);
            x += zoomLblW + 5;

            tbZoom = new TrackBar
            {
                Location = new Point(x, 6),
                Width = 148,
                Height = 32,
                Minimum = 10,
                Maximum = 500,
                Value = 100,
                TickFrequency = 50,
                SmallChange = 10,
                LargeChange = 30
            };
            tbZoom.Scroll += TbZoom_Scroll;
            toolPanel.Controls.Add(tbZoom);
            x += 155;

            btnFit = CreateButton("", "Fit to Screen (F)", IconKind.Fit, x, yCtrl - 1, 26, 26, (s, e) => EnableFitToWindow());

            // --- Status Bar ---
            lblStatus = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 26,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 0, 8, 0),
                BackColor = SystemColors.Control,
                Text = "Ready."
            };

            // --- Scrollable Canvas Container ---
            canvasContainer = new Panel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                BackColor = Color.FromArgb(45, 45, 48)
            };
            canvasContainer.Resize += (s, e) => UpdateCanvasLayout();
            canvasContainer.MouseWheel += CanvasArea_MouseWheel;

            canvas = new BufferedPictureBox
            {
                Location = new Point(0, 0),
                SizeMode = PictureBoxSizeMode.Normal,
                Cursor = Cursors.Default
            };

            canvas.MouseDown += Canvas_MouseDown;
            canvas.MouseMove += Canvas_MouseMove;
            canvas.MouseUp += Canvas_MouseUp;
            canvas.MouseCaptureChanged += Canvas_MouseCaptureChanged;
            canvas.MouseWheel += CanvasArea_MouseWheel;
            canvas.Paint += Canvas_Paint;

            canvasContainer.Controls.Add(canvas);

            this.Controls.Add(canvasContainer);
            this.Controls.Add(toolPanel);
            this.Controls.Add(lblStatus);

            this.KeyDown += MainForm_KeyDown;
            SetMode(ToolMode.Crop);
        }

        private void SetZoomSliderValue(int pct)
        {
            int clamped = Math.Max(tbZoom.Minimum, Math.Min(tbZoom.Maximum, pct));
            if (tbZoom.Value == clamped) return;
            isUpdatingZoomSlider = true;
            tbZoom.Value = clamped;
            isUpdatingZoomSlider = false;
        }

        private Button CreateButton(string text, string tooltip, IconKind? iconKind, int x, int y, int width, int height, EventHandler onClick)
        {
            Button btn = new Button
            {
                Text = text,
                Location = new Point(x, y),
                Width = width,
                Height = height,
                Padding = new Padding(4, 0, 4, 0)
            };

            if (iconKind.HasValue)
            {
                btn.Image = CreateStandardIcon(iconKind.Value);
                if (string.IsNullOrEmpty(text))
                {
                    btn.ImageAlign = ContentAlignment.MiddleCenter;
                }
                else
                {
                    btn.TextImageRelation = TextImageRelation.ImageBeforeText;
                    btn.ImageAlign = ContentAlignment.MiddleLeft;
                    btn.TextAlign = ContentAlignment.MiddleRight;
                }
            }
            else
            {
                btn.TextAlign = ContentAlignment.MiddleCenter;
            }

            if (!string.IsNullOrEmpty(tooltip) && buttonToolTip != null)
            {
                buttonToolTip.SetToolTip(btn, tooltip);
            }

            btn.Click += (s, e) =>
            {
                if (this.ActiveControl is NumericUpDown)
                {
                    this.ActiveControl = toolPanel;
                }
                onClick(s, e);
            };
            toolPanel.Controls.Add(btn);
            return btn;
        }

        private void AddSeparator(int x)
        {
            Label sep = new Label
            {
                BorderStyle = BorderStyle.Fixed3D,
                Location = new Point(x, 8),
                Size = new Size(2, 28)
            };
            toolPanel.Controls.Add(sep);
        }

        private bool IsBitmapValid(Bitmap bmp)
        {
            if (bmp == null) return false;
            try
            {
                return bmp.Width > 0 && bmp.Height > 0;
            }
            catch
            {
                return false;
            }
        }

        private void SwapActiveImage(Bitmap replacement, bool disposeOld)
        {
            Bitmap old = currentImage;
            currentImage = replacement;
            ClearDisplayCache();
            if (disposeOld && old != null && !Object.ReferenceEquals(old, replacement))
            {
                try { old.Dispose(); } catch { }
            }
        }

        private void EnsureDisplayCache(int dispW, int dispH)
        {
            if (!IsBitmapValid(currentImage) || dispW <= 0 || dispH <= 0) return;

            if (!displayCacheDirty &&
                scaledDisplayCache != null &&
                scaledDisplayCache.Width == dispW &&
                scaledDisplayCache.Height == dispH)
            {
                return;
            }

            Bitmap nextCache = new Bitmap(dispW, dispH, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(nextCache))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = (zoomFactor < 1.0)
                    ? InterpolationMode.Bilinear
                    : InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(currentImage, 0, 0, dispW, dispH);
            }

            if (scaledDisplayCache != null)
            {
                try { scaledDisplayCache.Dispose(); } catch { }
            }
            scaledDisplayCache = nextCache;
            displayCacheDirty = false;
        }

        private void UpdateDisplayCacheRegion(Rectangle imgBounds, int extraPaddingPx = 4)
        {
            if (!IsBitmapValid(currentImage) || scaledDisplayCache == null || displayCacheDirty) return;

            Rectangle clipped = Rectangle.Intersect(imgBounds, new Rectangle(0, 0, currentImage.Width, currentImage.Height));
            if (clipped.Width <= 0 || clipped.Height <= 0) return;

            Rectangle disp = ImageToCanvas(clipped);
            disp.Inflate(extraPaddingPx, extraPaddingPx);
            disp.Intersect(new Rectangle(0, 0, scaledDisplayCache.Width, scaledDisplayCache.Height));
            if (disp.Width <= 0 || disp.Height <= 0) return;

            double sx = (double)currentImage.Width / scaledDisplayCache.Width;
            double sy = (double)currentImage.Height / scaledDisplayCache.Height;
            RectangleF srcRect = new RectangleF(
                (float)(disp.X * sx),
                (float)(disp.Y * sy),
                (float)(disp.Width * sx),
                (float)(disp.Height * sy)
            );

            using (Graphics g = Graphics.FromImage(scaledDisplayCache))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.InterpolationMode = (zoomFactor < 1.0)
                    ? InterpolationMode.Bilinear
                    : InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(currentImage, disp, srcRect, GraphicsUnit.Pixel);
            }
        }

        // --- Keyboard Shortcuts ---
        private void EscClose_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                this.Close();
                e.Handled = true;
            }
        }

        private void DimensionBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                NumericUpDown box = sender as NumericUpDown;
                if (box != null)
                {
                    decimal parsed;
                    if (decimal.TryParse(box.Text, out parsed))
                    {
                        decimal clamped = Math.Max(box.Minimum, Math.Min(box.Maximum, parsed));
                        if (box.Value != clamped)
                        {
                            box.Value = clamped;
                        }
                        else if (box == numWidth)
                        {
                            NumWidth_ValueChanged(numWidth, EventArgs.Empty);
                        }
                        else if (box == numHeight)
                        {
                            NumHeight_ValueChanged(numHeight, EventArgs.Empty);
                        }
                    }
                }

                this.ActiveControl = toolPanel;
                ApplyCustomResize();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Escape)
            {
                this.Close();
                e.Handled = true;
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool editingNumber = (this.ActiveControl is NumericUpDown);

            if (keyData == (Keys.Control | Keys.Enter))
            {
                if (!editingNumber)
                {
                    RetakeScreenshot();
                    return true;
                }
            }
            else if (keyData == Keys.Escape)
            {
                this.Close();
                return true;
            }
            else if (keyData == (Keys.Control | Keys.N))
            {
                if (!editingNumber)
                {
                    CreateBlankImage(800, 600);
                    return true;
                }
            }
            else if (keyData == (Keys.Control | Keys.Y))
            {
                if (!editingNumber)
                {
                    if (cropImageRect.Width > 0 && cropImageRect.Height > 0)
                    {
                        ApplyCrop();
                    }
                    return true;
                }
            }
            else if (keyData == (Keys.Control | Keys.C))
            {
                if (!editingNumber)
                {
                    CopyToClipboard();
                    return true;
                }
            }
            else if (keyData == (Keys.Control | Keys.V))
            {
                if (!editingNumber)
                {
                    PasteFromClipboard();
                    return true;
                }
            }
            else if (keyData == (Keys.Control | Keys.O))
            {
                OpenImage();
                return true;
            }
            else if (keyData == (Keys.Control | Keys.S))
            {
                SaveImage();
                return true;
            }
            else if (keyData == (Keys.Control | Keys.Z))
            {
                if (!editingNumber)
                {
                    Undo();
                    return true;
                }
            }
            else if (keyData == Keys.F)
            {
                if (!editingNumber)
                {
                    EnableFitToWindow();
                    return true;
                }
            }
            else if (keyData == Keys.C)
            {
                if (!editingNumber)
                {
                    if (!rbCrop.Checked) rbCrop.Checked = true;
                    SetMode(ToolMode.Crop);
                    return true;
                }
            }
            else if (keyData == Keys.D)
            {
                if (!editingNumber)
                {
                    if (!rbDraw.Checked) rbDraw.Checked = true;
                    SetMode(ToolMode.Draw);
                    return true;
                }
            }
            else if (keyData == Keys.S)
            {
                if (!editingNumber)
                {
                    ScaleByFactor(0.75);
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void MainForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                this.Close();
                e.Handled = true;
            }
        }

        // --- Zoom & Fit Layout ---
        private double GetFitToWindowScale()
        {
            if (!IsBitmapValid(currentImage) || canvasContainer == null) return 1.0;
            int availW = Math.Max(50, canvasContainer.ClientSize.Width - 16);
            int availH = Math.Max(50, canvasContainer.ClientSize.Height - 16);
            double scaleX = (double)availW / currentImage.Width;
            double scaleY = (double)availH / currentImage.Height;
            double fitScale = Math.Min(scaleX, scaleY);
            return (fitScale > 0) ? fitScale : 1.0;
        }

        private int GetFitZoomPercent()
        {
            double fitScale = GetFitToWindowScale();
            return Math.Max(tbZoom.Minimum, Math.Min(tbZoom.Maximum, (int)Math.Ceiling(fitScale * 100.0)));
        }

        private void PushViewUndoSnapshot()
        {
            Point curScroll = new Point(
                -canvasContainer.AutoScrollPosition.X,
                -canvasContainer.AutoScrollPosition.Y
            );
            viewUndoList.Add(new ViewState(fitToWindow, zoomFactor, curScroll));
            while (viewUndoList.Count > MaxUndoSteps)
            {
                viewUndoList.RemoveAt(0);
            }
        }

        private void EnableFitToWindow()
        {
            fitToWindow = true;
            UpdateCanvasLayout();
            UpdateStatusBar();
        }

        private void TbZoom_Scroll(object sender, EventArgs e)
        {
            if (isUpdatingZoomSlider || !IsBitmapValid(currentImage)) return;

            int minZoomPct = GetFitZoomPercent();
            if (tbZoom.Value <= minZoomPct)
            {
                EnableFitToWindow();
                return;
            }

            ZoomToPercentage(tbZoom.Value, null, null, true);
        }

        private void CanvasArea_MouseWheel(object sender, MouseEventArgs e)
        {
            if (!IsBitmapValid(currentImage)) return;

            HandledMouseEventArgs hme = e as HandledMouseEventArgs;
            if (hme != null)
            {
                hme.Handled = true;
            }

            double fitScale = GetFitToWindowScale();
            int minZoomPct = GetFitZoomPercent();

            // Already at or below full-screen fit and scrolling down: do not zoom smaller
            if (e.Delta < 0 && (fitToWindow || zoomFactor <= fitScale + 0.001))
            {
                if (!fitToWindow)
                {
                    EnableFitToWindow();
                }
                return;
            }

            double anchorImgX;
            double anchorImgY;
            if (cropImageRect.Width > 0 && cropImageRect.Height > 0)
            {
                anchorImgX = cropImageRect.X + cropImageRect.Width / 2.0;
                anchorImgY = cropImageRect.Y + cropImageRect.Height / 2.0;
            }
            else
            {
                anchorImgX = currentImage.Width / 2.0;
                anchorImgY = currentImage.Height / 2.0;
            }

            double currentPct = fitToWindow ? (fitScale * 100.0) : (zoomFactor * 100.0);
            int step = (e.Delta > 0) ? 15 : -15;
            int nextPct = (int)Math.Round(currentPct + step);

            if (e.Delta < 0 && nextPct <= minZoomPct)
            {
                EnableFitToWindow();
                return;
            }

            nextPct = Math.Max(minZoomPct, Math.Min(tbZoom.Maximum, nextPct));
            ZoomToPercentage(nextPct, anchorImgX, anchorImgY, true);
        }

        private void ZoomToSelection()
        {
            if (!IsBitmapValid(currentImage) || cropImageRect.Width <= 0 || cropImageRect.Height <= 0) return;

            PushViewUndoSnapshot();

            int availW = Math.Max(50, canvasContainer.ClientSize.Width - 16);
            int availH = Math.Max(50, canvasContainer.ClientSize.Height - 16);

            double scaleX = (double)availW / cropImageRect.Width;
            double scaleY = (double)availH / cropImageRect.Height;
            double targetZoom = Math.Min(scaleX, scaleY);
            if (targetZoom <= 0) targetZoom = zoomFactor;

            int targetPct = Math.Max(tbZoom.Minimum, Math.Min(tbZoom.Maximum, (int)Math.Round(targetZoom * 100.0)));
            double centerImgX = cropImageRect.X + cropImageRect.Width / 2.0;
            double centerImgY = cropImageRect.Y + cropImageRect.Height / 2.0;

            ZoomToPercentage(targetPct, centerImgX, centerImgY, false);
            lastActionStatus = string.Format("Zoomed to selection ({0}%).", targetPct);
            UpdateStatusBar();
        }

        private void ZoomToPercentage(int targetPct, double? anchorImgX, double? anchorImgY, bool clampToFitOnZoomOut)
        {
            if (!IsBitmapValid(currentImage)) return;

            int minZoomPct = GetFitZoomPercent();
            int clampedPct = Math.Max(tbZoom.Minimum, Math.Min(tbZoom.Maximum, targetPct));

            if (clampToFitOnZoomOut && clampedPct <= minZoomPct)
            {
                EnableFitToWindow();
                return;
            }

            fitToWindow = false;
            SetZoomSliderValue(clampedPct);
            zoomFactor = clampedPct / 100.0;

            UpdateCanvasLayout(false);

            if (anchorImgX.HasValue && anchorImgY.HasValue)
            {
                int curScrollX = -canvasContainer.AutoScrollPosition.X;
                int curScrollY = -canvasContainer.AutoScrollPosition.Y;

                double origCanvasLeft = canvas.Left + curScrollX;
                double origCanvasTop = canvas.Top + curScrollY;

                double anchorNewCanvasX = origCanvasLeft + (anchorImgX.Value * zoomFactor);
                double anchorNewCanvasY = origCanvasTop + (anchorImgY.Value * zoomFactor);

                int maxScrollX = Math.Max(0, canvas.Right + curScrollX + 8 - canvasContainer.ClientSize.Width);
                int maxScrollY = Math.Max(0, canvas.Bottom + curScrollY + 8 - canvasContainer.ClientSize.Height);

                int desiredScrollX = (int)Math.Round(anchorNewCanvasX - (canvasContainer.ClientSize.Width / 2.0));
                int desiredScrollY = (int)Math.Round(anchorNewCanvasY - (canvasContainer.ClientSize.Height / 2.0));

                canvasContainer.AutoScrollPosition = new Point(
                    Math.Max(0, Math.Min(maxScrollX, desiredScrollX)),
                    Math.Max(0, Math.Min(maxScrollY, desiredScrollY))
                );
            }

            canvas.Invalidate();
            UpdateStatusBar();
        }

        private void UpdateCanvasLayout(bool invalidateCanvas = true)
        {
            if (!IsBitmapValid(currentImage) || canvasContainer == null) return;

            canvasContainer.SuspendLayout();
            try
            {
                if (fitToWindow)
                {
                    canvasContainer.AutoScrollPosition = new Point(0, 0);
                }

                double effectiveZoom;
                if (fitToWindow)
                {
                    effectiveZoom = GetFitToWindowScale();
                    int sliderVal = Math.Max(tbZoom.Minimum, Math.Min(tbZoom.Maximum, (int)Math.Round(effectiveZoom * 100.0)));
                    SetZoomSliderValue(sliderVal);
                }
                else
                {
                    effectiveZoom = zoomFactor;
                }

                lblZoom.Text = "Zoom:";
                zoomFactor = effectiveZoom;

                int dispW = Math.Max(1, (int)Math.Round(currentImage.Width * effectiveZoom));
                int dispH = Math.Max(1, (int)Math.Round(currentImage.Height * effectiveZoom));

                EnsureDisplayCache(dispW, dispH);

                if (canvas.Width != dispW || canvas.Height != dispH)
                {
                    canvas.Size = new Size(dispW, dispH);
                }

                int offsetX = Math.Max(8, (canvasContainer.ClientSize.Width - dispW) / 2);
                int offsetY = Math.Max(8, (canvasContainer.ClientSize.Height - dispH) / 2);
                if (canvas.Left != offsetX || canvas.Top != offsetY)
                {
                    canvas.Location = new Point(offsetX, offsetY);
                }
            }
            finally
            {
                canvasContainer.ResumeLayout(true);
            }

            if (invalidateCanvas)
            {
                canvas.Invalidate();
            }
        }

        private Point CanvasToImage(Point canvasPt)
        {
            if (!IsBitmapValid(currentImage) || canvas.Width <= 0 || canvas.Height <= 0) return Point.Empty;
            double ix = (double)canvasPt.X * currentImage.Width / canvas.Width;
            double iy = (double)canvasPt.Y * currentImage.Height / canvas.Height;
            int x = Math.Max(0, Math.Min(currentImage.Width, (int)Math.Round(ix)));
            int y = Math.Max(0, Math.Min(currentImage.Height, (int)Math.Round(iy)));
            return new Point(x, y);
        }

        private Rectangle ImageToCanvas(Rectangle imgRect)
        {
            if (!IsBitmapValid(currentImage) || imgRect.IsEmpty) return Rectangle.Empty;
            double sx = (double)canvas.Width / currentImage.Width;
            double sy = (double)canvas.Height / currentImage.Height;
            return new Rectangle(
                (int)Math.Round(imgRect.X * sx),
                (int)Math.Round(imgRect.Y * sy),
                (int)Math.Round(imgRect.Width * sx),
                (int)Math.Round(imgRect.Height * sy)
            );
        }

        private void InvalidateImageRegion(Rectangle imgBounds, int extraPaddingPx = 4)
        {
            if (!IsBitmapValid(currentImage) || canvas.Width <= 0 || canvas.Height <= 0) return;

            Rectangle clipped = Rectangle.Intersect(imgBounds, new Rectangle(0, 0, currentImage.Width, currentImage.Height));
            if (clipped.Width <= 0 || clipped.Height <= 0)
            {
                canvas.Invalidate();
                return;
            }

            UpdateDisplayCacheRegion(clipped, extraPaddingPx);

            Rectangle disp = ImageToCanvas(clipped);
            disp.Inflate(extraPaddingPx, extraPaddingPx);
            disp.Intersect(new Rectangle(0, 0, canvas.Width, canvas.Height));
            if (disp.Width > 0 && disp.Height > 0)
            {
                canvas.Invalidate(disp);
            }
        }

        // --- Image & View Management + Undo ---
        private void PushUndoSnapshot(Bitmap snap)
        {
            if (!IsBitmapValid(snap)) return;
            undoList.Add((Bitmap)snap.Clone());
            while (undoList.Count > MaxUndoSteps)
            {
                Bitmap oldest = undoList[0];
                undoList.RemoveAt(0);
                try { oldest.Dispose(); } catch { }
            }
        }

        private void ClearHistory()
        {
            foreach (Bitmap b in undoList)
            {
                try { b.Dispose(); } catch { }
            }
            undoList.Clear();
            viewUndoList.Clear();
        }

        private void SetImage(Bitmap newImg, bool saveUndo = true, string statusMsg = "Image updated.", bool resetFitAndCenter = false)
        {
            if (!IsBitmapValid(newImg)) return;

            EndActiveStroke();

            if (saveUndo && IsBitmapValid(currentImage))
            {
                PushUndoSnapshot(currentImage);
            }

            Bitmap formatted = new Bitmap(newImg.Width, newImg.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(formatted))
            {
                g.DrawImage(newImg, 0, 0, newImg.Width, newImg.Height);
            }

            SwapActiveImage(formatted, true);
            cropImageRect = Rectangle.Empty;
            lastActionStatus = statusMsg;

            if (resetFitAndCenter)
            {
                fitToWindow = true;
                canvasContainer.AutoScrollPosition = new Point(0, 0);
            }

            UpdateDimensionControls();
            UpdateCanvasLayout();
            UpdateStatusBar();
        }

        private void CreateBlankImage(int w, int h)
        {
            Bitmap bmp = new Bitmap(w, h);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
            }
            ClearHistory();
            SetImage(bmp, false, "Created blank image.", true);
            bmp.Dispose();
        }

        private void Undo()
        {
            EndActiveStroke();

            if (viewUndoList.Count > 0)
            {
                int lastViewIdx = viewUndoList.Count - 1;
                ViewState prevView = viewUndoList[lastViewIdx];
                viewUndoList.RemoveAt(lastViewIdx);

                fitToWindow = prevView.FitToWindow;
                zoomFactor = prevView.ZoomFactor;
                int clampedPct = Math.Max(tbZoom.Minimum, Math.Min(tbZoom.Maximum, (int)Math.Round(zoomFactor * 100.0)));
                SetZoomSliderValue(clampedPct);

                UpdateCanvasLayout(false);
                if (!fitToWindow)
                {
                    canvasContainer.AutoScrollPosition = prevView.ScrollPos;
                }
                canvas.Invalidate();
                lastActionStatus = "Undid zoom change.";
                UpdateStatusBar();
                return;
            }

            if (undoList.Count > 0)
            {
                int lastIdx = undoList.Count - 1;
                Bitmap prev = undoList[lastIdx];
                undoList.RemoveAt(lastIdx);

                SwapActiveImage(prev, true);
                cropImageRect = Rectangle.Empty;
                lastActionStatus = "Undid last action.";

                UpdateDimensionControls();
                UpdateCanvasLayout();
                UpdateStatusBar();
            }
        }

        private void UpdateStatusBar()
        {
            if (!IsBitmapValid(currentImage))
            {
                lblStatus.Text = lastActionStatus;
                return;
            }

            string modeName = (currentMode == ToolMode.Crop) ? "Crop" : "Draw";
            int zoomPct = (int)Math.Round(zoomFactor * 100.0);
            string zoomText = fitToWindow ? string.Format("Fit ({0}%)", zoomPct) : string.Format("{0}%", zoomPct);
            string cropInfo = (cropImageRect.Width > 0 && cropImageRect.Height > 0)
                ? string.Format("Sel: {0}x{1} (L-click zoom, outside L-click drop, R-click/^Y crop, ^C copy)", cropImageRect.Width, cropImageRect.Height)
                : "Sel: None";

            lblStatus.Text = string.Format(
                "{0} | {1}x{2}px (AR {3:0.##}) | Zoom: {4} | Mode: {5} | {6} | Undo: {7}/{8} | ^N ^Y ^C ^V ^O ^S ^Z ^Enter F C D S Enter Esc",
                lastActionStatus,
                currentImage.Width,
                currentImage.Height,
                aspectRatio,
                zoomText,
                modeName,
                cropInfo,
                Math.Max(undoList.Count, viewUndoList.Count),
                MaxUndoSteps
            );
        }

        // --- Clipboard & File I/O ---
        private void PasteFromClipboard()
        {
            if (Clipboard.ContainsImage())
            {
                using (Image clipImg = Clipboard.GetImage())
                {
                    if (clipImg != null)
                    {
                        using (Bitmap temp = new Bitmap(clipImg))
                        {
                            SetImage(temp, true, "Pasted from clipboard.");
                        }
                    }
                }
            }
            else
            {
                lastActionStatus = "Clipboard has no image.";
                UpdateStatusBar();
            }
        }

        private void CopyToClipboard()
        {
            if (!IsBitmapValid(currentImage)) return;

            try
            {
                Bitmap source = currentImage;
                string status = "Copied to clipboard.";

                if (cropImageRect.Width > 0 && cropImageRect.Height > 0)
                {
                    Rectangle validRect = Rectangle.Intersect(
                        cropImageRect,
                        new Rectangle(0, 0, currentImage.Width, currentImage.Height)
                    );
                    if (validRect.Width > 0 && validRect.Height > 0)
                    {
                        source = currentImage.Clone(validRect, PixelFormat.Format32bppArgb);
                        status = string.Format("Copied selection ({0}x{1}) to clipboard.", validRect.Width, validRect.Height);
                    }
                }

                Bitmap copyBmp = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(copyBmp))
                {
                    g.DrawImage(source, 0, 0, source.Width, source.Height);
                }

                if (!Object.ReferenceEquals(source, currentImage))
                {
                    source.Dispose();
                }

                Clipboard.SetDataObject(copyBmp, true);
                lastActionStatus = status;
                UpdateStatusBar();
            }
            catch (Exception ex)
            {
                lastActionStatus = "Copy error: " + ex.Message;
                UpdateStatusBar();
            }
        }

        private void OpenImage()
        {
            using (OpenFileDialog ofd = new OpenFileDialog())
            {
                ofd.Filter = "Image Files|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All Files|*.*";
                if (ofd.ShowDialog() == DialogResult.OK)
                {
                    try
                    {
                        using (Bitmap loaded = new Bitmap(ofd.FileName))
                        {
                            SetImage(loaded, true, "Opened: " + Path.GetFileName(ofd.FileName));
                        }
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Error loading image: " + ex.Message);
                    }
                }
            }
        }

        private void SaveImage()
        {
            if (!IsBitmapValid(currentImage)) return;

            using (SaveFileDialog sfd = new SaveFileDialog())
            {
                sfd.Filter = "PNG Image|*.png|JPEG Image|*.jpg|Bitmap Image|*.bmp";
                sfd.DefaultExt = "png";
                if (sfd.ShowDialog() == DialogResult.OK)
                {
                    ImageFormat fmt = ImageFormat.Png;
                    string ext = Path.GetExtension(sfd.FileName).ToLower();
                    if (ext == ".jpg" || ext == ".jpeg") fmt = ImageFormat.Jpeg;
                    else if (ext == ".bmp") fmt = ImageFormat.Bmp;

                    currentImage.Save(sfd.FileName, fmt);
                    lastActionStatus = "Saved: " + Path.GetFileName(sfd.FileName);
                    UpdateStatusBar();
                }
            }
        }

        // --- Resizing (Aspect Ratio Locked, Supports > 10,000 px) ---
        private void UpdateDimensionControls()
        {
            if (!IsBitmapValid(currentImage)) return;
            isUpdatingDimensions = true;
            aspectRatio = (double)currentImage.Width / currentImage.Height;
            numWidth.Value = Math.Max(numWidth.Minimum, Math.Min(numWidth.Maximum, currentImage.Width));
            numHeight.Value = Math.Max(numHeight.Minimum, Math.Min(numHeight.Maximum, currentImage.Height));
            isUpdatingDimensions = false;
        }

        private void NumWidth_ValueChanged(object sender, EventArgs e)
        {
            if (isUpdatingDimensions) return;
            isUpdatingDimensions = true;
            int newH = (int)Math.Round((double)numWidth.Value / aspectRatio);
            numHeight.Value = Math.Max(numHeight.Minimum, Math.Min(numHeight.Maximum, newH));
            isUpdatingDimensions = false;
        }

        private void NumHeight_ValueChanged(object sender, EventArgs e)
        {
            if (isUpdatingDimensions) return;
            isUpdatingDimensions = true;
            int newW = (int)Math.Round((double)numHeight.Value * aspectRatio);
            numWidth.Value = Math.Max(numWidth.Minimum, Math.Min(numWidth.Maximum, newW));
            isUpdatingDimensions = false;
        }

        private void ApplyCustomResize()
        {
            if (!IsBitmapValid(currentImage)) return;
            int targetW = (int)numWidth.Value;
            int targetH = (int)Math.Round((double)targetW / aspectRatio);
            if (targetH < 16) targetH = 16;
            ResizeImage(targetW, targetH);
        }

        private void ScaleByFactor(double factor)
        {
            if (!IsBitmapValid(currentImage)) return;
            int newW = Math.Max(16, (int)Math.Round(currentImage.Width * factor));
            int newH = Math.Max(16, (int)Math.Round(newW / aspectRatio));
            ResizeImage(newW, newH);
        }

        private void ResizeImage(int width, int height)
        {
            if (!IsBitmapValid(currentImage) || (width == currentImage.Width && height == currentImage.Height)) return;

            Bitmap resized = null;
            try
            {
                resized = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using (Graphics g = Graphics.FromImage(resized))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(currentImage, 0, 0, width, height);
                }

                SetImage(resized, true, string.Format("Resized to {0}x{1}.", width, height));
            }
            catch (OutOfMemoryException)
            {
                MessageBox.Show("Target resolution is too large for available memory.", "Resize Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Resize failed: " + ex.Message, "Resize Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally
            {
                if (resized != null)
                {
                    try { resized.Dispose(); } catch { }
                }
            }
        }

        // --- Left-Mouse Crop/Draw & Right-Mouse Move/Crop-Confirm ---
        private void SetMode(ToolMode mode)
        {
            EndActiveStroke();
            currentMode = mode;
            cropImageRect = Rectangle.Empty;
            canvas.Cursor = (mode == ToolMode.Draw) ? Cursors.Cross : Cursors.Default;
            canvas.Invalidate();
            lastActionStatus = (mode == ToolMode.Crop)
                ? "L-drag select, L-click sel to zoom, L-click outside to drop, R-click/^Y crop, ^C copy"
                : "L-drag draw, L-click sel to zoom, L-click outside to drop, R-click/^Y crop, ^C copy";
            UpdateStatusBar();
        }

        private void PickColor()
        {
            using (ColorDialog cd = new ColorDialog { Color = drawColor })
            {
                if (cd.ShowDialog() == DialogResult.OK)
                {
                    drawColor = cd.Color;
                    btnColor.BackColor = drawColor;
                }
            }
        }

        private void Canvas_MouseDown(object sender, MouseEventArgs e)
        {
            if (!IsBitmapValid(currentImage)) return;

            if (this.ActiveControl is NumericUpDown)
            {
                this.ActiveControl = canvasContainer;
            }

            if (e.Button == MouseButtons.Left)
            {
                if (currentMode == ToolMode.Draw)
                {
                    EndActiveStroke();
                    isDrawing = true;
                    PushUndoSnapshot(currentImage);
                    lastImagePos = CanvasToImage(e.Location);

                    float size = (float)numBrushSize.Value;
                    activeDrawGraphics = Graphics.FromImage(currentImage);
                    activeDrawGraphics.SmoothingMode = SmoothingMode.AntiAlias;
                    activeDrawPen = new Pen(drawColor, size)
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round
                    };

                    using (SolidBrush b = new SolidBrush(drawColor))
                    {
                        activeDrawGraphics.FillEllipse(b, lastImagePos.X - size / 2f, lastImagePos.Y - size / 2f, size, size);
                    }

                    int r = (int)Math.Ceiling(size) + 2;
                    InvalidateImageRegion(new Rectangle(lastImagePos.X - r, lastImagePos.Y - r, r * 2, r * 2), 6);
                    lastActionStatus = "Drew stroke.";
                    UpdateStatusBar();
                }
                else
                {
                    isCroppingDrag = true;
                    didCropDragMove = false;
                    leftDownScreenPos = e.Location;
                    cropStartImagePos = CanvasToImage(e.Location);
                }
            }
            else if (e.Button == MouseButtons.Right)
            {
                isPanning = true;
                didPanMove = false;
                lastPanMoveTick = 0;
                panStartScreenPos = canvasContainer.PointToClient(canvas.PointToScreen(e.Location));
                panStartScrollX = -canvasContainer.AutoScrollPosition.X;
                panStartScrollY = -canvasContainer.AutoScrollPosition.Y;
                canvas.Cursor = Cursors.SizeAll;
            }
        }

        private void Canvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!IsBitmapValid(currentImage)) return;

            if (isPanning && (e.Button & MouseButtons.Right) == MouseButtons.Right)
            {
                Point curContainerPt = canvasContainer.PointToClient(canvas.PointToScreen(e.Location));
                int dx = curContainerPt.X - panStartScreenPos.X;
                int dy = curContainerPt.Y - panStartScreenPos.Y;

                if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3)
                {
                    didPanMove = true;
                }

                int now = Environment.TickCount;
                if (unchecked(now - lastPanMoveTick) < 12) return;
                lastPanMoveTick = now;

                int maxX = Math.Max(0, canvasContainer.HorizontalScroll.Maximum - canvasContainer.HorizontalScroll.LargeChange + 1);
                int maxY = Math.Max(0, canvasContainer.VerticalScroll.Maximum - canvasContainer.VerticalScroll.LargeChange + 1);
                int nextX = Math.Max(0, Math.Min(maxX, panStartScrollX - dx));
                int nextY = Math.Max(0, Math.Min(maxY, panStartScrollY - dy));

                if (-canvasContainer.AutoScrollPosition.X != nextX || -canvasContainer.AutoScrollPosition.Y != nextY)
                {
                    canvasContainer.AutoScrollPosition = new Point(nextX, nextY);
                }
            }
            else if (isDrawing && (e.Button & MouseButtons.Left) == MouseButtons.Left && activeDrawGraphics != null && activeDrawPen != null)
            {
                Point imgPt = CanvasToImage(e.Location);
                if (imgPt == lastImagePos) return;

                activeDrawGraphics.DrawLine(activeDrawPen, lastImagePos, imgPt);

                int pad = (int)Math.Ceiling(activeDrawPen.Width) + 3;
                int minX = Math.Min(lastImagePos.X, imgPt.X) - pad;
                int minY = Math.Min(lastImagePos.Y, imgPt.Y) - pad;
                int maxX = Math.Max(lastImagePos.X, imgPt.X) + pad;
                int maxY = Math.Max(lastImagePos.Y, imgPt.Y) + pad;

                lastImagePos = imgPt;
                InvalidateImageRegion(new Rectangle(minX, minY, maxX - minX, maxY - minY), 6);
            }
            else if (isCroppingDrag && (e.Button & MouseButtons.Left) == MouseButtons.Left)
            {
                if (Math.Abs(e.X - leftDownScreenPos.X) > 3 || Math.Abs(e.Y - leftDownScreenPos.Y) > 3)
                {
                    didCropDragMove = true;
                }

                if (didCropDragMove)
                {
                    Point imgPt = CanvasToImage(e.Location);
                    int x = Math.Min(cropStartImagePos.X, imgPt.X);
                    int y = Math.Min(cropStartImagePos.Y, imgPt.Y);
                    int w = Math.Abs(cropStartImagePos.X - imgPt.X);
                    int h = Math.Abs(cropStartImagePos.Y - imgPt.Y);

                    cropImageRect = new Rectangle(x, y, w, h);
                    canvas.Invalidate();
                }
            }
        }

        private void Canvas_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                bool wasCroppingDrag = isCroppingDrag;
                bool wasDragMove = didCropDragMove;
                EndActiveStroke();
                isCroppingDrag = false;
                didCropDragMove = false;
                canvas.Cursor = (currentMode == ToolMode.Draw) ? Cursors.Cross : Cursors.Default;

                if (wasCroppingDrag && !wasDragMove && cropImageRect.Width > 0 && cropImageRect.Height > 0)
                {
                    Point imgPt = CanvasToImage(e.Location);
                    if (cropImageRect.Contains(imgPt))
                    {
                        ZoomToSelection();
                    }
                    else
                    {
                        cropImageRect = Rectangle.Empty;
                        lastActionStatus = "Selection dropped.";
                        canvas.Invalidate();
                    }
                }

                UpdateStatusBar();
            }
            else if (e.Button == MouseButtons.Right)
            {
                bool wasPanning = isPanning;
                isPanning = false;
                canvas.Cursor = (currentMode == ToolMode.Draw) ? Cursors.Cross : Cursors.Default;

                if (wasPanning && !didPanMove && cropImageRect.Width > 0 && cropImageRect.Height > 0)
                {
                    Point imgPt = CanvasToImage(e.Location);
                    if (cropImageRect.Contains(imgPt))
                    {
                        ApplyCrop();
                    }
                }
            }
        }

        private void Canvas_MouseCaptureChanged(object sender, EventArgs e)
        {
            if (!canvas.Capture)
            {
                isPanning = false;
                EndActiveStroke();
                isCroppingDrag = false;
                didCropDragMove = false;
                canvas.Cursor = (currentMode == ToolMode.Draw) ? Cursors.Cross : Cursors.Default;
            }
        }

        private void Canvas_Paint(object sender, PaintEventArgs e)
        {
            if (!IsBitmapValid(currentImage)) return;

            EnsureDisplayCache(canvas.Width, canvas.Height);
            if (scaledDisplayCache != null)
            {
                Rectangle clip = e.ClipRectangle;
                clip.Intersect(new Rectangle(0, 0, scaledDisplayCache.Width, scaledDisplayCache.Height));
                if (clip.Width > 0 && clip.Height > 0)
                {
                    e.Graphics.CompositingMode = CompositingMode.SourceCopy;
                    e.Graphics.DrawImage(scaledDisplayCache, clip, clip, GraphicsUnit.Pixel);
                }
            }

            if (cropImageRect.Width > 0 && cropImageRect.Height > 0)
            {
                Rectangle dispRect = ImageToCanvas(cropImageRect);
                if (dispRect.Width <= 0 || dispRect.Height <= 0) return;

                int right = Math.Min(canvas.Width, dispRect.Right);
                int bottom = Math.Min(canvas.Height, dispRect.Bottom);
                int left = Math.Max(0, dispRect.Left);
                int top = Math.Max(0, dispRect.Top);

                e.Graphics.CompositingMode = CompositingMode.SourceOver;
                using (SolidBrush dimBrush = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                {
                    if (top > 0)
                        e.Graphics.FillRectangle(dimBrush, 0, 0, canvas.Width, top);
                    if (bottom < canvas.Height)
                        e.Graphics.FillRectangle(dimBrush, 0, bottom, canvas.Width, canvas.Height - bottom);
                    if (left > 0 && bottom > top)
                        e.Graphics.FillRectangle(dimBrush, 0, top, left, bottom - top);
                    if (right < canvas.Width && bottom > top)
                        e.Graphics.FillRectangle(dimBrush, right, top, canvas.Width - right, bottom - top);
                }

                using (Pen borderPen = new Pen(Color.White, 1.5f) { DashStyle = DashStyle.Dash })
                {
                    e.Graphics.DrawRectangle(borderPen, dispRect);
                }
            }
        }

        private void ApplyCrop()
        {
            if (!IsBitmapValid(currentImage) || cropImageRect.Width <= 0 || cropImageRect.Height <= 0) return;

            Rectangle validRect = Rectangle.Intersect(cropImageRect, new Rectangle(0, 0, currentImage.Width, currentImage.Height));
            if (validRect.Width <= 0 || validRect.Height <= 0) return;

            using (Bitmap cropped = currentImage.Clone(validRect, PixelFormat.Format32bppArgb))
            {
                SetImage(cropped, true, string.Format("Cropped to {0}x{1}.", validRect.Width, validRect.Height), true);
            }
        }

        [STAThread]
        public static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}