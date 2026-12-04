using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using ClassroomCast.Teacher.Core;
using Microsoft.Win32;

namespace ClassroomCast.Teacher;

public partial class MainWindow : Window
{
    private readonly ChannelServer _server = new();
    private readonly ObservableCollection<StudentRow> _studentRows = new();
    private readonly ObservableCollection<string> _fileRows = new();
    private bool _live;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();

        foreach (QualityPreset q in Enum.GetValues<QualityPreset>())
            cmbQuality.Items.Add(new QualityItem(q));
        cmbQuality.SelectedItem = cmbQuality.Items.Cast<QualityItem>()
            .FirstOrDefault(i => i.Preset == _server.Settings.Quality) ?? cmbQuality.Items[0];

        foreach (var ip in ChannelServer.GetLocalIPv4Addresses())
            cmbIp.Items.Add(ip);
        if (cmbIp.Items.Count > 0) cmbIp.SelectedIndex = 0;
        cmbIp.IsEditable = true; // 允许手动填写

        txtPort.Text = _server.Settings.Port.ToString();
        txtPassword.Text = _server.Settings.Password;
        if (string.IsNullOrWhiteSpace(txtPassword.Text))
            txtPassword.Text = GeneratePassword();

        lvStudents.ItemsSource = _studentRows;
        lbFiles.ItemsSource = _fileRows;

        _server.StudentsChanged += () => Dispatcher.Invoke(RefreshStudents);
        _server.MessageReceived += m => Dispatcher.Invoke(() => AppendMessage(m));
        _server.Log += s => Dispatcher.Invoke(() => lblLog.Text = $"[{DateTime.Now:HH:mm:ss}] {s}");
        _server.FilesChanged += () => Dispatcher.Invoke(RefreshFiles);

        Loaded += async (_, _) =>
        {
            await Task.Run(() => FfmpegCapture.EnsureFfmpeg()); // 单文件发布时提前释放 ffmpeg
            await RefreshMicsAsync();
            // 命令行带 --autostart 时自动开播（便于脚本化部署与测试）
            if (Environment.GetCommandLineArgs().Contains("--autostart"))
                btnBroadcast_Click(this, new RoutedEventArgs());
        };
        Closing += MainWindow_Closing;
        RefreshFiles();
    }

    // ---------- 开播 / 停止 ----------

    private async void btnBroadcast_Click(object sender, RoutedEventArgs e)
    {
        if (!_live)
        {
            if (!int.TryParse(txtPort.Text, out int port) || port < 1 || port > 65535)
            {
                MessageBox.Show("端口号无效", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(txtPassword.Text))
            {
                MessageBox.Show("请设置频道密码", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            btnBroadcast.IsEnabled = false;
            try
            {
                var s = _server.Settings;
                s.Port = port;
                s.Password = txtPassword.Text.Trim();
                s.Quality = SelectedQuality;
                s.MicDevice = SelectedMic;
                SettingsStore.Save(s);

                await _server.StartAsync(port);
                bool withAudio = chkAudio.IsChecked == true && !string.IsNullOrWhiteSpace(s.MicDevice);
                _server.StartBroadcast(s.Quality, s.MicDevice, withAudio);

                _live = true;
                btnBroadcast.Content = "停 播";
                btnBroadcast.Background = System.Windows.Media.Brushes.DarkOrange;
                btnRecord.IsEnabled = true;
                lblStatus.Text = "● 直播中";
                lblStatus.Foreground = System.Windows.Media.Brushes.ForestGreen;
                lblStudentUrl.Text = $"学生访问地址：http://{cmbIp.Text}:{port}   （密码：{s.Password}）";
            }
            catch (Exception ex)
            {
                App.LogError("开播失败", ex);
                MessageBox.Show($"开播失败：{ex.Message}", "错误", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            btnBroadcast.IsEnabled = true;
        }
        else
        {
            await StopLiveAsync();
        }
    }

    private async Task StopLiveAsync()
    {
        btnBroadcast.IsEnabled = false;
        if (_server.Recorder.IsRecording) StopRecording();
        _server.StopBroadcast();
        await _server.StopAsync();
        _live = false;
        btnBroadcast.Content = "开 播";
        btnBroadcast.Background = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2E7D32"));
        btnRecord.IsEnabled = false;
        lblStatus.Text = "● 未开播";
        lblStatus.Foreground = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#C62828"));
        lblStudentUrl.Text = "学生访问地址：—（开播后显示）";
        btnBroadcast.IsEnabled = true;
    }

    // ---------- 画质切换 ----------

    private QualityPreset SelectedQuality
        => (cmbQuality.SelectedItem as QualityItem)?.Preset ?? QualityPreset.Balanced;

    private const string NoAudioItem = "（无音频）";

    private string SelectedMic
    {
        get
        {
            var item = cmbMic.SelectedItem?.ToString() ?? "";
            return item == NoAudioItem ? "" : item;
        }
    }

    private void cmbQuality_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || cmbQuality.SelectedItem is not QualityItem item) return;
        var q = item.Preset;
        _server.Settings.Quality = q;
        SettingsStore.Save(_server.Settings);
        if (_live && _server.Broadcaster.IsLive)
        {
            bool withAudio = chkAudio.IsChecked == true && SelectedMic.Length > 0;
            _server.StartBroadcast(q, SelectedMic, withAudio);
            _server.LogMessage($"画质已切换为：{q.DisplayName()}");
        }
    }

    // ---------- 录制 ----------

    private void btnRecord_Click(object sender, RoutedEventArgs e)
    {
        if (!_server.Recorder.IsRecording)
        {
            var dir = string.IsNullOrWhiteSpace(_server.Settings.RecordDir)
                ? SettingsStore.DefaultRecordDir
                : _server.Settings.RecordDir;
            _server.Recorder.Start(dir);
            btnRecord.Content = "■ 停止录制";
            lblRecord.Text = "● 录制中";
        }
        else
        {
            StopRecording();
        }
    }

    private void StopRecording()
    {
        var path = _server.Recorder.Stop();
        btnRecord.Content = "● 开始录制";
        lblRecord.Text = "";
        _server.LogMessage($"录制已保存：{path}");
    }

    // ---------- 学生管理 ----------

    private void RefreshStudents()
    {
        var students = _server.Students;
        runCount.Text = students.Count.ToString();
        var selectedToken = (lvStudents.SelectedItem as StudentRow)?.Token;
        _studentRows.Clear();
        foreach (var s in students.OrderBy(s => s.JoinedAt))
            _studentRows.Add(new StudentRow(s));
        if (selectedToken != null)
            lvStudents.SelectedItem = _studentRows.FirstOrDefault(r => r.Token == selectedToken);
        UpdateStudentButtons();
    }

    private void lvStudents_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateStudentButtons();

    private void UpdateStudentButtons()
    {
        bool has = lvStudents.SelectedItem != null;
        btnMute.IsEnabled = has;
        btnKick.IsEnabled = has;
    }

    private async void btnMute_Click(object sender, RoutedEventArgs e)
    {
        if (lvStudents.SelectedItem is not StudentRow row) return;
        await _server.SetMuteAsync(row.Token, !row.Muted);
    }

    private async void btnKick_Click(object sender, RoutedEventArgs e)
    {
        if (lvStudents.SelectedItem is not StudentRow row) return;
        if (MessageBox.Show($"确定将 {row.Nickname} 移出频道？", "确认",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            await _server.KickAsync(row.Token);
    }

    // ---------- 消息 ----------

    private void AppendMessage(ChatMessage m)
    {
        var line = m.Kind switch
        {
            "chat" => $"[{m.Time:HH:mm:ss}] {m.Nick}：{m.Text}",
            "danmaku" => $"[{m.Time:HH:mm:ss}] [弹幕] {m.Nick}：{m.Text}",
            _ => $"[{m.Time:HH:mm:ss}] — {m.Text}"
        };
        lbMessages.Items.Add(line);
        if (lbMessages.Items.Count > 500) lbMessages.Items.RemoveAt(0);
        lbMessages.ScrollIntoView(lbMessages.Items[^1]);
    }

    // ---------- 文件 ----------

    private void RefreshFiles()
    {
        _fileRows.Clear();
        foreach (var f in _server.Files)
            _fileRows.Add($"{f.Name}  ({FormatSize(f.Size)})");
    }

    private void btnAddFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "选择要下发的文件" };
        if (dlg.ShowDialog() != true) return;
        foreach (var path in dlg.FileNames)
        {
            try { _server.AddFile(path); }
            catch (Exception ex) { MessageBox.Show($"添加失败：{ex.Message}", "错误"); }
        }
    }

    private void btnRemoveFile_Click(object sender, RoutedEventArgs e)
    {
        int idx = lbFiles.SelectedIndex;
        if (idx < 0) return;
        var files = _server.Files;
        if (idx < files.Count) _server.RemoveFile(files[idx].Id);
    }

    private async void btnNotifyFile_Click(object sender, RoutedEventArgs e)
    {
        int idx = lbFiles.SelectedIndex;
        if (idx < 0)
        {
            MessageBox.Show("请先在列表中选中一个文件", "提示");
            return;
        }
        var files = _server.Files;
        if (idx < files.Count) await _server.NotifyFileAsync(files[idx]);
    }

    // ---------- 其他 ----------

    private void btnRandomPwd_Click(object sender, RoutedEventArgs e) => txtPassword.Text = GeneratePassword();

    private async void btnRefreshMic_Click(object sender, RoutedEventArgs e) => await RefreshMicsAsync();

    private async Task RefreshMicsAsync()
    {
        btnRefreshMic.IsEnabled = false;
        cmbMic.Items.Clear();
        cmbMic.Items.Add(NoAudioItem);
        try
        {
            var mics = await Task.Run(FfmpegCapture.ListAudioDevices);
            foreach (var m in mics) cmbMic.Items.Add(m);
            var saved = _server.Settings.MicDevice;
            var idx = saved.Length > 0 ? cmbMic.Items.IndexOf(saved) : -1;
            cmbMic.SelectedIndex = idx >= 0 ? idx : (cmbMic.Items.Count > 1 ? 1 : 0);
        }
        catch { cmbMic.SelectedIndex = 0; }
        btnRefreshMic.IsEnabled = true;
    }

    private class QualityItem
    {
        public QualityPreset Preset { get; }
        public string Name => Preset.DisplayName();
        public QualityItem(QualityPreset p) => Preset = p;
    }

    private static string GeneratePassword()
        => Random.Shared.Next(0, 1000000).ToString("D6");

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):F1} KB",
        _ => $"{bytes} B"
    };

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        if (_live || _server.IsRunning)
        {
            e.Cancel = true;
            _closing = true;
            if (_server.Recorder.IsRecording) _server.Recorder.Stop();
            _server.StopBroadcast();
            await _server.StopAsync();
            Close();
        }
    }

    private class StudentRow
    {
        public string Token { get; }
        public string Nickname { get; }
        public string Ip { get; }
        public DateTime JoinedAt { get; }
        public bool Muted { get; }
        public string StatusText => Muted ? "已禁言" : "";

        public StudentRow(StudentSession s)
        {
            Token = s.Token;
            Nickname = s.Nickname;
            Ip = s.Ip;
            JoinedAt = s.JoinedAt;
            Muted = s.Muted;
        }
    }
}
