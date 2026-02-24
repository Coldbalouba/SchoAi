using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace SchoAI;

public class MainForm : Form
{
    private readonly Button _startButton;
    private readonly Button _reloadButton;
    private readonly Button _shutdownButton;
    private readonly Label _statusLabel;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly Icon _appIcon;
    private readonly LinkLabel _linkLabel;
    private readonly SimpleServer _server;
    private bool _serverRunning;

    public MainForm()
    {
        Text = "SchoAI Server";
        MinimumSize = new Size(400, 350);
        Size = new Size(400, 450);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10, FontStyle.Regular, GraphicsUnit.Point);
        BackColor = Color.FromArgb(243, 244, 246); // Modern light gray background

        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        _server = new SimpleServer(webRoot);

        _appIcon = IconFactory.CreateAppIcon();
        Icon = _appIcon;

        _trayMenu = new ContextMenuStrip();
        _trayMenu.Renderer = new ToolStripProfessionalRenderer(new ModernColorTable()); // Custom renderer if possible, or just standard
        _trayMenu.Items.Add("Show SchoAI", null, (_, _) => RestoreFromTray());
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add("Exit", null, (_, _) => Close());

        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "SchoAI",
            Visible = false,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        // Modern Button Styling
        _startButton = CreateButton("▶ Start Server", OnStartServer, Color.FromArgb(79, 70, 229)); // Indigo
        _reloadButton = CreateButton("↻ Reload Resources", OnReloadServer, Color.FromArgb(107, 114, 128)); // Gray
        _shutdownButton = CreateButton("■ Stop Server", OnShutdownServer, Color.FromArgb(239, 68, 68)); // Red
        // DNS blocking removed - using proxy-based blocking instead (automatic, no client config needed)

        _statusLabel = new Label
        {
            Text = "Ready to start",
            TextAlign = ContentAlignment.MiddleCenter,
            Dock = DockStyle.Fill,
            AutoSize = false,
            Font = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Point),
            ForeColor = Color.FromArgb(55, 65, 81),
            BackColor = Color.White,
            Margin = new Padding(0, 10, 0, 10) // Spacing
        };
        // Remove border for cleaner look, use Paint event for rounded border if needed, 
        // but for now simple flat is better than FixedSingle 3D look.
        _statusLabel.Paint += (s, e) => 
        {
            ControlPaint.DrawBorder(e.Graphics, _statusLabel.ClientRectangle, Color.FromArgb(229, 231, 235), ButtonBorderStyle.Solid);
        };

        _linkLabel = new LinkLabel
        {
            Text = "Student link: -",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            AutoSize = false,
            LinkBehavior = LinkBehavior.HoverUnderline,
            LinkColor = Color.FromArgb(79, 70, 229),
            ActiveLinkColor = Color.FromArgb(67, 56, 202),
            Font = new Font("Segoe UI", 9, FontStyle.Regular, GraphicsUnit.Point),
            Margin = new Padding(0, 5, 0, 0)
        };
        _linkLabel.LinkClicked += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_server.StudentLink))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = _server.StudentLink,
                    UseShellExecute = true
                });
            }
        };

        var headerLabel = new Label
        {
            Text = "SchoAI Control",
            Dock = DockStyle.Top,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font("Segoe UI Semibold", 16, FontStyle.Bold),
            ForeColor = Color.FromArgb(17, 24, 39),
            Height = 40,
            Margin = new Padding(0, 0, 0, 10)
        };

        var containerPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(25),
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            ColumnCount = 1,
            RowCount = 8,
            AutoSize = true,
            Padding = new Padding(0)
        };
        
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Header
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 55)); // Start
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 55)); // Reload
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 55)); // Stop
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 60)); // Status
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize)); // Link

        layout.Controls.Add(headerLabel, 0, 0);
        layout.Controls.Add(_startButton, 0, 1);
        layout.Controls.Add(_reloadButton, 0, 2);
        layout.Controls.Add(_shutdownButton, 0, 3);
        layout.Controls.Add(_statusLabel, 0, 4);
        layout.Controls.Add(_linkLabel, 0, 5);

        containerPanel.Controls.Add(layout);
        Controls.Add(containerPanel);

        Resize += (_, _) =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                MinimizeToTray();
            }
        };

        FormClosing += (_, _) => _trayIcon.Visible = false;
    }

    // Helper class for custom coloring
    private class ModernColorTable : ProfessionalColorTable
    {
        public override Color MenuItemSelected => Color.FromArgb(243, 244, 246);
        public override Color MenuItemBorder => Color.Transparent;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _trayIcon.Dispose();
            _trayMenu.Dispose();
            _appIcon.Dispose();
        }

        base.Dispose(disposing);
    }

    private Button CreateButton(string text, EventHandler onClick, Color baseColor)
    {
        var button = new Button
        {
            Text = text,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 12), // More spacing
            FlatStyle = FlatStyle.Flat,
            BackColor = baseColor,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            Cursor = Cursors.Hand,
            Height = 45
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(baseColor);
        button.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(baseColor);
        
        button.Click += onClick;
        return button;
    }

    private void OnStartServer(object? sender, EventArgs e)
    {
        if (_serverRunning)
        {
            _statusLabel.Text = "Server already running";
            return;
        }

        try
        {
            const int port = 5055;
            var adminUrl = _server.Start(port);

            // Start DNS server for network-level blocking
            try
            {
                if (!_server.StartDnsServer())
                {
                    _statusLabel.Text = "Warning: DNS server failed to start. Network blocking disabled.";
                    _serverRunning = true; // Still run web server even if DNS fails
                }
                else
                {
                    _serverRunning = true;
                    _statusLabel.Text = $"Server running on localhost:{port} (DNS blocking active)";
                }
            }
            catch (Exception dnsEx)
            {
                _serverRunning = true; // Still run web server
                _statusLabel.Text = $"Server running on localhost:{port} (DNS blocking failed: {dnsEx.Message})";
            }

            _linkLabel.Text = $"Student link: {_server.StudentLink}";

            Process.Start(new ProcessStartInfo
            {
                FileName = adminUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _serverRunning = false;
            _statusLabel.Text = $"Start failed: {ex.Message}";
        }
    }

    private void OnReloadServer(object? sender, EventArgs e)
    {
        if (!_serverRunning)
        {
            _statusLabel.Text = "Start the server first";
            return;
        }

        try
        {
            _server.Reload();

            // Reload DNS server blocked sites if running
            if (_server.IsDnsServerRunning)
            {
                _server.StopDnsServer();
                if (_server.StartDnsServer())
                {
                    _statusLabel.Text = "Server reloaded (DNS blocking active)";
                }
                else
                {
                    _statusLabel.Text = "Server reloaded (DNS blocking failed)";
                }
            }
            else
            {
                _statusLabel.Text = "Server reloaded";
            }

            _linkLabel.Text = $"Student link: {_server.StudentLink}";
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Reload failed: {ex.Message}";
        }
    }

    private void OnShutdownServer(object? sender, EventArgs e)
    {
        if (!_serverRunning)
        {
            _statusLabel.Text = "Server is not running";
            return;
        }

        _server.StopDnsServer();
        _server.Stop();
        _serverRunning = false;
        _statusLabel.Text = "Server shut down";
        _linkLabel.Text = "Student link: -";
    }


    private void MinimizeToTray()
    {
        Hide();
        _trayIcon.Visible = true;
        _trayIcon.ShowBalloonTip(800, "SchoAI", "Running in the tray.", ToolTipIcon.Info);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        _trayIcon.Visible = false;
        Activate();
    }

    private static class IconFactory
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        internal static Icon CreateAppIcon()
        {
            using var bmp = new Bitmap(48, 48);
            using var graphics = Graphics.FromImage(bmp);
            graphics.Clear(Color.FromArgb(79, 70, 229)); // Modern Indigo
            graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            using var brush = new SolidBrush(Color.White);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using var font = new Font("Segoe UI", 22, FontStyle.Bold, GraphicsUnit.Pixel);
            graphics.DrawString("S", font, brush, new RectangleF(0, 0, bmp.Width, bmp.Height), format);

            IntPtr hIcon = bmp.GetHicon();
            using var iconFromHandle = Icon.FromHandle(hIcon);
            var clone = (Icon)iconFromHandle.Clone();
            DestroyIcon(hIcon);
            return clone;
        }
    }
}
