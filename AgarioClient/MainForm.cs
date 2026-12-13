using System.Buffers.Binary;
using System.Drawing.Drawing2D;
using System.Net.Sockets;
using System.Numerics;
using System.Text;

namespace AgarioClient;

public partial class MainForm : Form
{
    private static readonly Color[] Palette =
    [
        Color.Gray,
        Color.FromArgb(231, 76, 60),
        Color.FromArgb(46, 204, 113),
        Color.FromArgb(52, 152, 219),
        Color.FromArgb(155, 89, 182),
        Color.FromArgb(241, 196, 15),
        Color.FromArgb(230, 126, 34),
        Color.FromArgb(26, 188, 156),
        Color.FromArgb(233, 30, 99),
        Color.FromArgb(0, 188, 212),
        Color.FromArgb(139, 195, 74),
        Color.FromArgb(255, 87, 34),
        Color.FromArgb(63, 81, 181),
        Color.FromArgb(255, 193, 7),
        Color.FromArgb(121, 85, 72),
        Color.FromArgb(96, 125, 139),
        Color.FromArgb(103, 58, 183),
        Color.FromArgb(3, 169, 244),
        Color.FromArgb(205, 220, 57),
        Color.FromArgb(244, 67, 54)
    ];

    private struct CellView
    {
        public int Id;
        public int OwnerId;
        public float X, Y, Mass;
        public byte ColorIndex;
    }

    private struct FoodView
    {
        public float X, Y, Mass;
        public byte ColorIndex;
    }

    private readonly record struct LeaderItem(int PlayerId, float Mass, string Name);

    // Элементы экрана подключения
    private readonly Panel _loginPanel;
    private readonly TextBox _ipBox;
    private readonly TextBox _nameBox;
    private readonly Button _connectBtn;
    private readonly Label _statusLabel;

    // Сеть
    private TcpClient? _tcp;
    private NetworkStream? _tcpStream;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private int _playerId;
    private uint _udpToken;
    private string _myName = "Player";
    private float _worldWidth = 4000f;
    private float _worldHeight = 4000f;

    // Состояние мира (защищено _stateLock)
    private readonly object _stateLock = new();
    private readonly List<CellView> _cells = new(64);
    private readonly List<FoodView> _renderFood = new(256);
    private readonly List<FoodView> _assemblingFood = new(256);
    private readonly List<LeaderItem> _leaderboard = new(10);
    private readonly Dictionary<int, string> _playerNames = new();

    private uint _lastCellTick;
    private uint _assemblingFoodTick;
    private byte _receivedFoodChunks;
    private uint _lastFoodSnapshotTick;

    private Vector2 _viewCenter = new(2000f, 2000f);
    private float _viewRadius = 240f;
    private bool _isDead;
    private string _killerName = "";

    // Камера и управление
    private Vector2 _camPos = new(2000f, 2000f);
    private float _camZoom = 1.7f;
    private bool _aoiDebugMode;
    private Point _mouseScreenPos;
    private bool _pendingSplit;
    private bool _pendingEject;
    private uint _udpSequence;
    private int _inputTickDivider;

    private readonly System.Windows.Forms.Timer _renderTimer;

    public MainForm()
    {
        InitializeComponent();

        Text = "Agar.io Client (TCP + UDP)";
        Width = 1100;
        Height = 720;
        BackColor = Color.FromArgb(245, 248, 250);
        DoubleBuffered = true;
        KeyPreview = true;

        _loginPanel = new Panel
        {
            Size = new Size(340, 230),
            BackColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };

        var title = new Label
        {
            Text = "Подключение к серверу",
            Font = new Font("Segoe UI", 13, FontStyle.Bold),
            Location = new Point(20, 16),
            AutoSize = true
        };

        var ipLbl = new Label { Text = "IP сервера:", Location = new Point(20, 56), AutoSize = true };
        _ipBox = new TextBox { Text = "127.0.0.1", Location = new Point(20, 76), Width = 295 };

        var nameLbl = new Label { Text = "Никнейм:", Location = new Point(20, 108), AutoSize = true };
        _nameBox = new TextBox { Text = $"Player_{Random.Shared.Next(10, 99)}", Location = new Point(20, 128), Width = 295 };

        _connectBtn = new Button
        {
            Text = "Войти в игру",
            Location = new Point(20, 165),
            Width = 295,
            Height = 34,
            BackColor = Color.FromArgb(46, 204, 113),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 10, FontStyle.Bold)
        };
        _connectBtn.Click += async (_, _) => await ConnectAsync();

        _statusLabel = new Label
        {
            Text = "",
            ForeColor = Color.Crimson,
            Location = new Point(20, 204),
            Width = 295
        };

        _loginPanel.Controls.AddRange([title, ipLbl, _ipBox, nameLbl, _nameBox, _connectBtn, _statusLabel]);
        Controls.Add(_loginPanel);
        CenterLoginPanel();

        Resize += (_, _) => CenterLoginPanel();
        MouseMove += (_, e) => _mouseScreenPos = e.Location;
        KeyDown += OnGameKeyDown;
        FormClosing += (_, _) => Disconnect();

        _renderTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _renderTimer.Tick += OnFrameTick;
    }

    private void CenterLoginPanel()
    {
        _loginPanel.Location = new Point(
            (ClientSize.Width - _loginPanel.Width) / 2,
            (ClientSize.Height - _loginPanel.Height) / 2);
    }

    private async Task ConnectAsync()
    {
        string host = _ipBox.Text.Trim();
        _myName = string.IsNullOrWhiteSpace(_nameBox.Text) ? "Player" : _nameBox.Text.Trim();
        _connectBtn.Enabled = false;
        _statusLabel.Text = "Подключение...";

        try
        {
            _cts = new CancellationTokenSource();
            _tcp = new TcpClient { NoDelay = true };
            await _tcp.ConnectAsync(host, 7777, _cts.Token);
            _tcpStream = _tcp.GetStream();

            byte[] nameBytes = Encoding.UTF8.GetBytes(_myName);
            int payloadLen = 1 + 2 + nameBytes.Length;
            byte[] loginReq = new byte[4 + payloadLen];
            BinaryPrimitives.WriteInt32LittleEndian(loginReq.AsSpan(0, 4), payloadLen);
            loginReq[4] = 0x01;
            BinaryPrimitives.WriteUInt16LittleEndian(loginReq.AsSpan(5, 2), (ushort)nameBytes.Length);
            nameBytes.CopyTo(loginReq.AsSpan(7));
            await _tcpStream.WriteAsync(loginReq, _cts.Token);

            byte[] lenBuf = new byte[4];
            await _tcpStream.ReadExactlyAsync(lenBuf, _cts.Token);
            int respLen = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
            byte[] resp = new byte[respLen];
            await _tcpStream.ReadExactlyAsync(resp, _cts.Token);

            _playerId = BinaryPrimitives.ReadInt32LittleEndian(resp.AsSpan(1, 4));
            _udpToken = BinaryPrimitives.ReadUInt32LittleEndian(resp.AsSpan(5, 4));
            _worldWidth = BinaryPrimitives.ReadSingleLittleEndian(resp.AsSpan(9, 4));
            _worldHeight = BinaryPrimitives.ReadSingleLittleEndian(resp.AsSpan(13, 4));

            lock (_stateLock)
            {
                _playerNames[_playerId] = _myName;
            }

            _udp = new UdpClient();
            _udp.Connect(host, 7778);

            _loginPanel.Visible = false;
            Focus();
            _renderTimer.Start();

            _ = Task.Run(() => TcpReceiveLoopAsync(_cts.Token));
            _ = Task.Run(() => UdpReceiveLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            _statusLabel.Text = $"Ошибка: {ex.Message}";
            _connectBtn.Enabled = true;
            Disconnect();
        }
    }

    private async Task TcpReceiveLoopAsync(CancellationToken ct)
    {
        if (_tcpStream == null) return;
        byte[] lenBuf = new byte[4];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _tcpStream.ReadExactlyAsync(lenBuf, ct);
                int len = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                byte[] p = new byte[len];
                await _tcpStream.ReadExactlyAsync(p, ct);

                if (p[0] == 0x82)
                {
                    byte count = p[1];
                    int offset = 2;
                    var list = new List<LeaderItem>(count);
                    for (int i = 0; i < count; i++)
                    {
                        int pid = BinaryPrimitives.ReadInt32LittleEndian(p.AsSpan(offset, 4));
                        float mass = BinaryPrimitives.ReadSingleLittleEndian(p.AsSpan(offset + 4, 4));
                        ushort nLen = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(offset + 8, 2));
                        string name = Encoding.UTF8.GetString(p, offset + 10, nLen);
                        offset += 10 + nLen;
                        list.Add(new LeaderItem(pid, mass, name));
                    }

                    lock (_stateLock)
                    {
                        _leaderboard.Clear();
                        _leaderboard.AddRange(list);
                        foreach (var item in list)
                            _playerNames[item.PlayerId] = item.Name;
                    }
                }
                else if (p[0] == 0x83)
                {
                    ushort nLen = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(5, 2));
                    string killer = Encoding.UTF8.GetString(p, 7, nLen);
                    lock (_stateLock)
                    {
                        _isDead = true;
                        _killerName = killer;
                    }
                }
            }
        }
        catch { }
    }

    private async Task UdpReceiveLoopAsync(CancellationToken ct)
    {
        if (_udp == null) return;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var res = await _udp.ReceiveAsync(ct);
                byte[] d = res.Buffer;
                if (d.Length < 5) continue;

                if (d[0] == 0x90 && d.Length >= 19)
                {
                    uint tick = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(1, 4));
                    float vx = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(5, 4));
                    float vy = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(9, 4));
                    float vr = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(13, 4));
                    ushort count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(17, 2));

                    lock (_stateLock)
                    {
                        if (tick >= _lastCellTick)
                        {
                            _lastCellTick = tick;
                            _viewCenter = new Vector2(vx, vy);
                            _viewRadius = vr;

                            _cells.Clear();
                            int offset = 19;
                            for (int i = 0; i < count && offset + 21 <= d.Length; i++)
                            {
                                _cells.Add(new CellView
                                {
                                    Id = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(offset, 4)),
                                    OwnerId = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(offset + 4, 4)),
                                    X = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 8, 4)),
                                    Y = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 12, 4)),
                                    Mass = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 16, 4)),
                                    ColorIndex = d[offset + 20]
                                });
                                offset += 21;
                            }

                            if (_cells.Any(c => c.OwnerId == _playerId))
                                _isDead = false;

                            if (tick - _lastFoodSnapshotTick > 15)
                                _renderFood.Clear();
                        }
                    }
                }
                else if (d[0] == 0x91 && d.Length >= 9)
                {
                    uint tick = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(1, 4));
                    byte totalChunks = d[6];
                    ushort count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(7, 2));

                    lock (_stateLock)
                    {
                        if (tick < _assemblingFoodTick) continue;

                        if (tick > _assemblingFoodTick)
                        {
                            if (_assemblingFood.Count > 0)
                            {
                                _renderFood.Clear();
                                _renderFood.AddRange(_assemblingFood);
                            }
                            _assemblingFoodTick = tick;
                            _receivedFoodChunks = 0;
                            _assemblingFood.Clear();
                        }

                        int offset = 9;
                        for (int i = 0; i < count && offset + 17 <= d.Length; i++)
                        {
                            _assemblingFood.Add(new FoodView
                            {
                                X = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 4, 4)),
                                Y = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 8, 4)),
                                Mass = BinaryPrimitives.ReadSingleLittleEndian(d.AsSpan(offset + 12, 4)),
                                ColorIndex = d[offset + 16]
                            });
                            offset += 17;
                        }

                        _receivedFoodChunks++;
                        _lastFoodSnapshotTick = tick;
                        if (_receivedFoodChunks >= totalChunks)
                        {
                            _renderFood.Clear();
                            _renderFood.AddRange(_assemblingFood);
                            _assemblingFood.Clear();
                        }
                    }
                }
            }
        }
        catch { }
    }

    private void OnGameKeyDown(object? sender, KeyEventArgs e)
    {
        if (_loginPanel.Visible) return;

        if (e.KeyCode == Keys.Space)
        {
            _pendingSplit = true;
            SendUdpInput();
        }
        else if (e.KeyCode == Keys.W)
        {
            _pendingEject = true;
            SendUdpInput();
        }
        else if (e.KeyCode == Keys.Tab)
        {
            _aoiDebugMode = !_aoiDebugMode;
            e.SuppressKeyPress = true;
        }
        else if (e.KeyCode == Keys.R && _isDead && _tcpStream != null)
        {
            byte[] resp = [1, 0, 0, 0, 0x02];
            _ = _tcpStream.WriteAsync(resp);
        }
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData == Keys.Tab || base.IsInputKey(keyData);

    private void OnFrameTick(object? sender, EventArgs e)
    {
        if (++_inputTickDivider >= 2)
        {
            _inputTickDivider = 0;
            SendUdpInput();
        }

        Vector2 targetCam;
        float viewR;
        lock (_stateLock)
        {
            targetCam = _viewCenter;
            viewR = _viewRadius;
        }

        _camPos = Vector2.Lerp(_camPos, targetCam, 0.22f);
        float baseZoom = Math.Min(ClientSize.Width, ClientSize.Height) / (viewR * 1.65f);
        float targetZoom = _aoiDebugMode ? baseZoom * 0.55f : baseZoom;
        _camZoom += (targetZoom - _camZoom) * 0.15f;

        Invalidate();
    }

    private void SendUdpInput()
    {
        if (_udp == null || _playerId == 0) return;

        float worldX = _camPos.X + (_mouseScreenPos.X - ClientSize.Width / 2f) / Math.Max(0.05f, _camZoom);
        float worldY = _camPos.Y + (_mouseScreenPos.Y - ClientSize.Height / 2f) / Math.Max(0.05f, _camZoom);

        byte flags = 0;
        if (_pendingSplit) flags |= 0x01;
        if (_pendingEject) flags |= 0x02;
        _pendingSplit = false;
        _pendingEject = false;

        byte[] pkt = new byte[22];
        pkt[0] = 0x10;
        BinaryPrimitives.WriteInt32LittleEndian(pkt.AsSpan(1, 4), _playerId);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(5, 4), _udpToken);
        BinaryPrimitives.WriteUInt32LittleEndian(pkt.AsSpan(9, 4), ++_udpSequence);
        BinaryPrimitives.WriteSingleLittleEndian(pkt.AsSpan(13, 4), worldX);
        BinaryPrimitives.WriteSingleLittleEndian(pkt.AsSpan(17, 4), worldY);
        pkt[21] = flags;

        try { _udp.Send(pkt, pkt.Length); } catch { }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_loginPanel.Visible) return;

        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        List<CellView> cellsCopy;
        List<FoodView> foodCopy;
        List<LeaderItem> lbCopy;
        Dictionary<int, string> namesCopy;
        Vector2 viewCenter;
        float viewR;
        bool isDead;
        string killerName;

        lock (_stateLock)
        {
            cellsCopy = [.. _cells];
            foodCopy = [.. _renderFood];
            lbCopy = [.. _leaderboard];
            namesCopy = new Dictionary<int, string>(_playerNames);
            viewCenter = _viewCenter;
            viewR = _viewRadius;
            isDead = _isDead;
            killerName = _killerName;
        }

        var savedState = g.Save();
        g.TranslateTransform(ClientSize.Width / 2f, ClientSize.Height / 2f);
        g.ScaleTransform(_camZoom, _camZoom);
        g.TranslateTransform(-_camPos.X, -_camPos.Y);

        using var gridPen = new Pen(Color.FromArgb(225, 232, 238), 1f / _camZoom);
        float step = 200f;
        float minX = Math.Max(0, MathF.Floor((_camPos.X - ClientSize.Width / (2f * _camZoom)) / step) * step);
        float maxX = Math.Min(_worldWidth, _camPos.X + ClientSize.Width / (2f * _camZoom) + step);
        float minY = Math.Max(0, MathF.Floor((_camPos.Y - ClientSize.Height / (2f * _camZoom)) / step) * step);
        float maxY = Math.Min(_worldHeight, _camPos.Y + ClientSize.Height / (2f * _camZoom) + step);

        for (float x = minX; x <= maxX; x += step) g.DrawLine(gridPen, x, 0, x, _worldHeight);
        for (float y = minY; y <= maxY; y += step) g.DrawLine(gridPen, 0, y, _worldWidth, y);

        using var borderPen = new Pen(Color.Crimson, 6f / _camZoom);
        g.DrawRectangle(borderPen, 0, 0, _worldWidth, _worldHeight);

        foreach (var f in foodCopy)
        {
            float r = MathF.Sqrt(f.Mass / MathF.PI) * 5.2f;
            using var brush = new SolidBrush(Palette[f.ColorIndex % Palette.Length]);
            g.FillEllipse(brush, f.X - r, f.Y - r, r * 2, r * 2);
        }

        cellsCopy.Sort((a, b) => a.Mass.CompareTo(b.Mass));
        using var nameFont = new Font("Segoe UI", 14f, FontStyle.Bold);
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        foreach (var c in cellsCopy)
        {
            float r = MathF.Sqrt(c.Mass / MathF.PI) * 4.2f;
            Color fill = Palette[c.ColorIndex % Palette.Length];
            Color outline = ControlPaint.Dark(fill, 0.25f);

            using var brush = new SolidBrush(fill);
            using var pen = new Pen(outline, Math.Max(2f, r * 0.08f));
            g.FillEllipse(brush, c.X - r, c.Y - r, r * 2, r * 2);
            g.DrawEllipse(pen, c.X - r, c.Y - r, r * 2, r * 2);

            string label = namesCopy.TryGetValue(c.OwnerId, out var n) ? n : $"#{c.OwnerId}";
            float fontScale = Math.Max(0.35f, r / 28f);
            var textState = g.Save();
            g.TranslateTransform(c.X, c.Y);
            g.ScaleTransform(fontScale, fontScale);
            g.DrawString($"{label}\n{(int)c.Mass}", nameFont, Brushes.White, 0, 0, sf);
            g.Restore(textState);
        }

        if (_aoiDebugMode)
        {
            using var aoiPen = new Pen(Color.DarkOrange, 3f / _camZoom) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(aoiPen, viewCenter.X - viewR, viewCenter.Y - viewR, viewR * 2, viewR * 2);
        }

        g.Restore(savedState);

        DrawLeaderboard(g, lbCopy);

        string hudText = $"Игрок: {_myName} | Видимо: клеток={cellsCopy.Count}, корма={foodCopy.Count}\n" +
                         $"Пробел — деление | W — сброс массы | Tab — показать границу AoI ({(_aoiDebugMode ? "ВКЛ" : "ВЫКЛ")})";
        using var hudBg = new SolidBrush(Color.FromArgb(165, 25, 30, 35));
        g.FillRectangle(hudBg, 12, ClientSize.Height - 54, 580, 42);
        g.DrawString(hudText, Font, Brushes.White, 20, ClientSize.Height - 48);

        if (isDead)
        {
            using var overlay = new SolidBrush(Color.FromArgb(140, 0, 0, 0));
            g.FillRectangle(overlay, ClientRectangle);
            using var bigFont = new Font("Segoe UI", 24, FontStyle.Bold);
            g.DrawString($"Вас поглотил: {killerName}\nНажмите [R] для возрождения",
                bigFont, Brushes.White, ClientSize.Width / 2f, ClientSize.Height / 2f, sf);
        }
    }

    private void DrawLeaderboard(Graphics g, List<LeaderItem> lb)
    {
        int boxW = 210;
        int boxH = 34 + lb.Count * 20;
        int x = ClientSize.Width - boxW - 14;
        int y = 14;

        using var bg = new SolidBrush(Color.FromArgb(170, 25, 30, 35));
        g.FillRectangle(bg, x, y, boxW, boxH);

        using var headerFont = new Font("Segoe UI", 10, FontStyle.Bold);
        g.DrawString("Таблица лидеров", headerFont, Brushes.Gold, x + 10, y + 8);

        for (int i = 0; i < lb.Count; i++)
        {
            var item = lb[i];
            Brush brush = item.PlayerId == _playerId ? Brushes.LightGreen : Brushes.White;
            g.DrawString($"{i + 1}. {item.Name} ({(int)item.Mass})", Font, brush, x + 10, y + 30 + i * 20);
        }
    }

    private void Disconnect()
    {
        _renderTimer.Stop();
        _cts?.Cancel();
        _udp?.Dispose();
        _tcp?.Dispose();
    }
}