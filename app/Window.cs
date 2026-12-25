using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TrayChat
{
    public static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        public static void Run(string folder, string data, IPAddress address, int port)
        {
            bool first;
            using (var openChat = new EventWaitHandle(false, EventResetMode.AutoReset, "TrayChat-" + port, out first))
            {
                if (!first)
                {
                    openChat.Set(); // already running: that one opens its window
                    return;
                }
                SetProcessDPIAware(); // sharp text on scaled screens
                Application.EnableVisualStyles();
                var tray = new Tray(folder, data, new IPEndPoint(address, port));
                ThreadPool.RegisterWaitForSingleObject(openChat, delegate { tray.OpenFromOutside(); }, null, -1, false);
                Application.Run(tray);
            }
        }
    }

    class Tray : ApplicationContext
    {
        readonly SynchronizationContext ui = new WindowsFormsSynchronizationContext();
        readonly NotifyIcon icon;
        readonly MenuItem backup;
        readonly Store store;
        readonly Server server;
        ChatWindow window;

        [DllImport("kernel32.dll")]
        static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

        public Tray(string folder, string data, IPEndPoint endpoint)
        {
            store = new Store(data);
            server = new Server(store, data, endpoint, File.ReadAllBytes(Path.Combine(folder, "phone.html")));
            icon = new NotifyIcon
            {
                Icon = new Icon(Path.Combine(folder, "TrayChat.ico"), SystemInformation.SmallIconSize),
                Text = "TrayChat",
                ContextMenu = new ContextMenu(new[]
                {
                    new MenuItem("Open chat", delegate { Open(); }),
                    new MenuItem("Pair phone", delegate { Open(); window.StartPairing(); }),
                    backup = new MenuItem("Internet backup", delegate { SwitchBackup(); }),
                    new MenuItem("Exit", delegate { icon.Dispose(); ExitThread(); })
                }),
                Visible = true
            };
            icon.ContextMenu.Popup += delegate { backup.Checked = server.Backup != null; };
            icon.MouseClick += (s, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                if (window == null) Open();
                else window.Close();
            };
            icon.BalloonTipClicked += delegate { Open(); };
            store.Added += m => ui.Post(delegate { ShowNew(m); }, null);
            server.Changed += () => ui.Post(delegate
            {
                if (window != null) window.ShowStatus();
                else ReleaseMemory();
            }, null);
            server.Start();
            if (!server.Paired) Open();
            ReleaseMemory();
        }

        public void OpenFromOutside() { ui.Post(delegate { Open(); }, null); }

        void Open()
        {
            if (window == null)
            {
                window = new ChatWindow(store, server, ui);
                window.FormClosed += delegate
                {
                    window = null;
                    server.ClosePairing();
                    ui.Post(delegate { ReleaseMemory(); }, null);
                };
                window.Show();
                if (!server.Paired) window.StartPairing();
            }
            window.Activate();
        }

        // The address comes from the clipboard, because nobody types one like that.
        void SwitchBackup()
        {
            const string Title = "TrayChat internet backup";
            if (server.Backup != null)
            {
                if (MessageBox.Show("The internet backup is on, with this database:\n\n" + server.Backup.Database + "\n\nTurn it off?", Title, MessageBoxButtons.YesNo) == DialogResult.Yes)
                    server.UseBackup("");
                return;
            }
            string database = Clipboard.GetText().Trim().TrimEnd('/');
            if (!Regex.IsMatch(database, @"^https://[a-z0-9.-]+\.(firebaseio\.com|firebasedatabase\.app)$"))
            {
                MessageBox.Show("Copy the address of your Firebase database first, then choose Internet backup again.\n\nThe README shows how to make a database.", Title);
                return;
            }
            if (MessageBox.Show("Use this database as internet backup?\n\n" + database, Title, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            try
            {
                Relay.Check(database);
                server.UseBackup(database);
                MessageBox.Show("The internet backup is on.\n\nOn your phone, on your home Wi-Fi, open the chat page again and tap \"Use it away from home\".", Title);
            }
            catch (Exception e)
            {
                MessageBox.Show("The database refused a test message. Compare its address and rules with the README.\n\n" + e.Message, Title);
            }
        }

        // PowerShell's own start-up code, a closed window and a finished connection are not needed again, so their memory goes back to Windows.
        static void ReleaseMemory()
        {
            using (Process self = Process.GetCurrentProcess()) SetProcessWorkingSetSize(self.Handle, (IntPtr)(-1), (IntPtr)(-1));
        }

        void ShowNew(ChatMessage m)
        {
            if (window != null) window.ShowNew();
            else if (m.FromPhone) icon.ShowBalloonTip(5000, "Phone", m.Photo == "" ? m.Text : "Photo", ToolTipIcon.None);
        }
    }

    // Built when opened and thrown away when closed, so it uses no memory in between.
    class ChatWindow : Form
    {
        readonly Store store;
        readonly Server server;
        readonly SynchronizationContext ui;
        readonly FlowLayoutPanel list = new FlowLayoutPanel();
        readonly TextBox box = new TextBox();
        readonly Label pairing = new Label();
        readonly ToolTip tip = new ToolTip();
        Task background = Task.FromResult(0);
        long last;

        public ChatWindow(Store store, Server server, SynchronizationContext ui)
        {
            this.store = store;
            this.server = server;
            this.ui = ui;

            Font = SystemFonts.MessageBoxFont;
            BackColor = SystemColors.Window;
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ShowInTaskbar = false;
            TopMost = true; // stays visible while you drag a photo from another window
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(Dip(340), Dip(480));
            Rectangle screen = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(screen.Right - Width - Dip(12), screen.Bottom - Height - Dip(12));

            list.Dock = DockStyle.Fill;
            list.AutoScroll = true;
            list.FlowDirection = FlowDirection.TopDown;
            list.WrapContents = false;
            list.Padding = new Padding(Dip(10), 0, 0, 0); // no top padding: the scroll range would miss it and cut off the last message
            list.TabIndex = 1;

            box.Dock = DockStyle.Bottom;
            box.Multiline = true;
            box.MaxLength = 0; // the store refuses long texts with a message instead of cutting them off
            box.Height = Dip(60);
            box.AccessibleName = "Message";
            box.KeyDown += (s, e) =>
            {
                if (e.KeyCode != Keys.Enter || e.Shift) return;
                e.SuppressKeyPress = true;
                SendText();
            };

            pairing.Dock = DockStyle.Top;
            pairing.Padding = new Padding(Dip(12));
            pairing.Font = new Font(Font.FontFamily, 11);
            pairing.BackColor = SystemColors.Control;
            pairing.ForeColor = SystemColors.ControlText;
            pairing.UseMnemonic = false;
            pairing.Visible = false;

            Controls.Add(list);
            Controls.Add(box);
            Controls.Add(pairing);
            ActiveControl = box;

            AllowDrop = true;
            DragEnter += (s, e) => { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            DragDrop += (s, e) => SendPhotos((string[])e.Data.GetData(DataFormats.FileDrop));
            Disposed += delegate { tip.Dispose(); };

            ShowStatus();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            ShowNew(); // not earlier: scrolling to the newest message needs a real window
        }

        // Form.DeviceDpi says 96 here whatever the real scaling is, because PowerShell has no config file that turns it on.
        static int Dip(int size)
        {
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero)) return (int)(size * screen.DpiX / 96);
        }

        public void ShowStatus()
        {
            Relay backup = server.Backup;
            Text = "TrayChat: " + (server.Problem ?? (server.Connected ? "phone connected" : backup == null ? "phone not connected"
                : backup.Connected ? "using the internet backup" : "internet backup can't connect"));
            pairing.Visible = server.PairingOpen;
        }

        public void StartPairing()
        {
            string address = server.Address(), code = server.OpenPairing();
            pairing.Text = address == null
                ? "This PC isn't connected to a network. Connect it to your Wi-Fi, then choose Pair phone again."
                : "On your phone, on the same Wi-Fi, open this in Chrome:\n" + address + "\n\nThen enter this code: " + code.Insert(3, " ");
            pairing.Height = pairing.GetPreferredSize(new Size(ClientSize.Width, 0)).Height;
            pairing.Visible = true;
        }

        // Adds every message this window doesn't show yet.
        public void ShowNew()
        {
            list.SuspendLayout();
            foreach (ChatMessage m in store.After(last))
            {
                list.Controls.Add(NewBubble(m));
                last = m.Id;
            }
            while (list.Controls.Count > Store.Keep) list.Controls[0].Dispose();
            list.ResumeLayout();
            list.AutoScrollPosition = new Point(0, list.DisplayRectangle.Height);
        }

        Bubble NewBubble(ChatMessage m)
        {
            int row = ClientSize.Width - SystemInformation.VerticalScrollBarWidth - Dip(20);
            var bubble = new Bubble(m, store.ThumbnailPath(m), Font, row, Dip(8));
            bubble.Click += delegate
            {
                try
                {
                    if (m.Photo != "") Process.Start(store.PhotoPath(m));
                    else
                    {
                        Clipboard.SetDataObject(m.Text.Replace("\n", "\r\n"), true, 5, 100);
                        Say("Copied", bubble, 1200);
                    }
                }
                catch (Exception e) { Say(e.Message, box, 5000); }
            };
            return bubble;
        }

        void Say(string text, Control over, int time)
        {
            if (!IsDisposed) tip.Show(text, over, 0, -Dip(24), time);
        }

        void SendText()
        {
            try
            {
                store.AddText(false, box.Text);
                box.Clear();
            }
            catch (Exception e) { Say(e.Message, box, 5000); }
        }

        void SendPhotos(string[] files)
        {
            foreach (string file in files) InBackground(() => store.AddPhoto(false, file));
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == Keys.Escape)
            {
                Close();
                return true;
            }
            return (key == (Keys.Control | Keys.V) && PastePhoto()) || base.ProcessCmdKey(ref msg, key);
        }

        // False means there is no photo to paste, so the text box handles the key.
        bool PastePhoto()
        {
            try
            {
                if (Clipboard.ContainsText()) return false; // Word and Excel add a picture of the copied text
                if (Clipboard.ContainsFileDropList())
                {
                    SendPhotos(Clipboard.GetFileDropList().Cast<string>().ToArray());
                    return true;
                }
                Image image = Clipboard.GetImage();
                if (image == null) return false;
                InBackground(delegate
                {
                    string temp = Path.GetTempFileName();
                    try
                    {
                        using (image) image.Save(temp, ImageFormat.Png);
                        store.AddPhoto(false, temp);
                    }
                    finally { File.Delete(temp); }
                });
            }
            catch (ExternalException) { Say("The clipboard is busy. Try again.", box, 5000); }
            return true;
        }

        // Large photos take a moment, so they are read off the UI thread, one at a time and in order.
        void InBackground(Action work)
        {
            background = background.ContinueWith(delegate
            {
                try { work(); }
                catch (Exception e) { ui.Post(delegate { Say(e.Message, box, 5000); }, null); }
            });
        }
    }

    // One message. A real control, so the Tab and Enter keys and screen readers work on it.
    class Bubble : Control
    {
        const TextFormatFlags Wrap = TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl
            | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;

        readonly ChatMessage message;
        readonly string thumbnail;
        readonly int gap;

        public Bubble(ChatMessage message, string thumbnail, Font font, int row, int gap)
        {
            this.message = message;
            this.thumbnail = thumbnail;
            this.gap = gap;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
            Font = font;
            Cursor = Cursors.Hand;
            AccessibleRole = AccessibleRole.PushButton;

            int widest = row * 4 / 5;
            if (message.Photo != "")
            {
                AccessibleName = "Photo";
                double scale = Math.Min(1, Math.Min((double)widest / message.Width, (double)widest / message.Height));
                Size = new Size(Math.Max(gap * 4, (int)(message.Width * scale)), Math.Max(gap * 4, (int)(message.Height * scale)));
            }
            else
            {
                AccessibleName = message.Text;
                Size text = TextRenderer.MeasureText(message.Text, font, new Size(widest - gap * 2, int.MaxValue), Wrap);
                // Windows can't place controls beyond 32,767 pixels, so 50 long texts must fit in that. Copying still gives all of it.
                Size = new Size(text.Width + gap * 2, Math.Min(text.Height, gap * 50) + gap * 2);
            }
            Margin = new Padding(message.FromPhone ? 0 : row - Width, gap / 2, 0, gap / 2);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent.BackColor);
            if (message.Photo != "" && File.Exists(thumbnail))
            {
                // Read from disk for each paint, so 50 photos don't sit in memory.
                using (Image image = Image.FromFile(thumbnail)) e.Graphics.DrawImage(image, ClientRectangle);
            }
            else
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var shape = new GraphicsPath())
                using (var fill = new SolidBrush(message.FromPhone ? SystemColors.Control : SystemColors.Highlight))
                {
                    int corner = gap * 2, right = Width - corner - 1, bottom = Height - corner - 1;
                    shape.AddArc(0, 0, corner, corner, 180, 90);
                    shape.AddArc(right, 0, corner, corner, 270, 90);
                    shape.AddArc(right, bottom, corner, corner, 0, 90);
                    shape.AddArc(0, bottom, corner, corner, 90, 90);
                    e.Graphics.FillPath(fill, shape);
                }
                TextRenderer.DrawText(e.Graphics, message.Text, Font, Rectangle.Inflate(ClientRectangle, -gap, -gap),
                    message.FromPhone ? SystemColors.ControlText : SystemColors.HighlightText, Wrap);
            }
            if (Focused) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }

        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) OnClick(EventArgs.Empty);
        }
    }
}
