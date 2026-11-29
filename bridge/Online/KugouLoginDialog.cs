using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;

namespace LxMusic.Bridge.Online
{
    internal sealed class KugouLoginDialog : Form
    {
        private readonly OnlineAccountStore _accounts;
        private readonly PictureBox _picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
            AccessibleName = "酷狗登录二维码" };
        private readonly Label _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
        private readonly Button _refresh = new Button { Text = "刷新二维码", AutoSize = true };
        private readonly Timer _timer = new Timer { Interval = 2000 };
        private readonly string _mid = Guid.NewGuid().ToString("N");
        private OnlineHttpRequestHandle _request;
        private string _key;
        private DateTime _expires;
        private bool _closed;

        internal KugouLoginDialog(OnlineAccountStore accounts)
        {
            _accounts = accounts;
            Text = "酷狗音乐扫码登录";
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(360, 440);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 4 };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            layout.Controls.Add(new Label { Text = "请用酷狗音乐 App 扫码并确认登录", AutoSize = true, Anchor = AnchorStyles.None }, 0, 0);
            layout.Controls.Add(_picture, 0, 1);
            layout.Controls.Add(_status, 0, 2);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(_refresh);
            layout.Controls.Add(buttons, 0, 3);
            Controls.Add(layout);
            CancelButton = cancel;
            _refresh.Click += async (sender, args) => await RefreshCode();
            _timer.Tick += async (sender, args) => await Poll();
            Shown += async (sender, args) => await RefreshCode();
            FormClosing += (sender, args) => { _closed = true; _timer.Stop(); _request?.Cancel(); };
        }

        private async Task RefreshCode()
        {
            _timer.Stop();
            _refresh.Enabled = false;
            _key = null;
            _request?.Cancel();
            var request = _request = new OnlineHttpRequestHandle();
            _picture.Image?.Dispose();
            _picture.Image = null;
            _status.Text = "正在获取二维码…";
            try
            {
                var data = await Task.Run(() => KugouAccountApi.BeginLogin(_mid, request));
                if (_closed) return;
                _key = data.Value<string>("qrcode");
                _picture.Image = DecodeImage(data.Value<string>("qrcode_img"));
                if (string.IsNullOrEmpty(_key)) throw new InvalidOperationException("酷狗没有返回二维码，请刷新重试");
                _expires = DateTime.UtcNow.AddMinutes(3);
                _status.Text = "等待扫码；请在手机上确认授权。";
                _timer.Start();
            }
            catch (Exception) { if (!_closed) _status.Text = "获取二维码失败，请检查网络后刷新。"; }
            finally { if (!_closed) _refresh.Enabled = true; }
        }

        private async Task Poll()
        {
            _timer.Stop();
            _refresh.Enabled = false;
            var keepPolling = true;
            try
            {
                if (DateTime.UtcNow >= _expires)
                {
                    _status.Text = "二维码已过期，请刷新二维码。";
                    keepPolling = false;
                    return;
                }
                var data = await Task.Run(() => KugouAccountApi.PollLogin(_key, _mid, _request));
                if (_closed) return;
                switch (data.Value<int?>("status"))
                {
                    case 1: _status.Text = "等待扫码；请在手机上确认授权。"; break;
                    case 2: _status.Text = "已扫码，请在酷狗音乐 App 中确认登录。"; break;
                    case 4:
                        KugouAccountApi.SaveLogin(data, _mid, _accounts);
                        DialogResult = DialogResult.OK;
                        Close();
                        break;
                    default:
                        keepPolling = false;
                        _status.Text = "二维码已失效或授权已取消，请刷新后重试。";
                        break;
                }
            }
            catch (Exception)
            {
                if (!_closed) _status.Text = "检查登录或保存账号失败，请重试；原有账号会保留。";
                keepPolling = false;
            }
            finally
            {
                if (!_closed)
                {
                    _refresh.Enabled = true;
                    if (keepPolling) _timer.Start();
                }
            }
        }

        internal static Bitmap DecodeImage(string dataUrl)
        {
            const string prefix = "data:image/png;base64,";
            if (dataUrl == null || !dataUrl.StartsWith(prefix, StringComparison.Ordinal) || dataUrl.Length > 350000)
                throw new InvalidOperationException("酷狗返回了无效的二维码图片");
            var bytes = Convert.FromBase64String(dataUrl.Substring(prefix.Length));
            if (bytes.Length < 24 || bytes[0] != 137 || bytes[1] != 80 || bytes[2] != 78 || bytes[3] != 71 ||
                bytes[16] != 0 || bytes[17] != 0 || bytes[18] > 4 || bytes[20] != 0 || bytes[21] != 0 || bytes[22] > 4)
                throw new InvalidOperationException("酷狗二维码图片尺寸无效");
            using (var stream = new MemoryStream(bytes))
            using (var image = Image.FromStream(stream)) return new Bitmap(image);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _closed = true;
                _request?.Cancel();
                _timer.Dispose();
                _picture.Image?.Dispose();
            }
            base.Dispose(disposing);
        }

        internal sealed class WindowOwner : IWin32Window
        {
            internal WindowOwner(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; }
        }
    }
}
