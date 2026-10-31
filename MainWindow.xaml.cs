using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace PulsePlayer;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TrackItem> _tracks = new();
    private readonly DispatcherTimer _timer;
    private bool _isSeeking;
    private bool _isPlaying;
    private int _currentIndex = -1;

    public MainWindow()
    {
        InitializeComponent();
        PlaylistList.ItemsSource = _tracks;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _timer.Tick += (_, _) => UpdateProgress();
        _timer.Start();
    }

    private void AddMusic_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Add music to PulsePlayer",
            Filter = "Audio files|*.mp3;*.wav;*.wma;*.m4a;*.aac;*.flac;*.mp4;*.asf;*.wmv|All files|*.*",
            Multiselect = true,
            CheckFileExists = true
        };

        if (dialog.ShowDialog(this) != true) return;

        foreach (var path in dialog.FileNames)
        {
            if (_tracks.Any(t => string.Equals(t.Path, path, StringComparison.OrdinalIgnoreCase)))
                continue;

            _tracks.Add(new TrackItem(path));
        }

        TrackCountText.Text = $"{_tracks.Count} TRACKS";
        if (_currentIndex < 0 && _tracks.Count > 0)
            PlaylistList.SelectedIndex = 0;
    }

    private void PlaylistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlaylistList.SelectedIndex < 0) return;
        PlayTrack(PlaylistList.SelectedIndex);
    }

    private void PlayTrack(int index)
    {
        if (index < 0 || index >= _tracks.Count) return;

        _currentIndex = index;
        PlaylistList.SelectedIndex = index;
        var track = _tracks[index];
        NowPlayingTitle.Text = track.Title;
        NowPlayingSubtitle.Text = track.FileName;
        ProgressSlider.Value = 0;
        CurrentTimeText.Text = "0:00";
        DurationText.Text = "0:00";

        try
        {
            Player.Stop();
            Player.Source = new Uri(track.Path, UriKind.Absolute);
            Player.Play();
            _isPlaying = true;
            PlayPauseButton.Content = "Ⅱ";
        }
        catch (Exception ex)
        {
            ShowPlaybackError(ex.Message);
        }
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_currentIndex < 0)
        {
            if (_tracks.Count > 0) PlayTrack(0);
            else AddMusic_Click(sender, e);
            return;
        }

        if (_isPlaying)
        {
            Player.Pause();
            _isPlaying = false;
            PlayPauseButton.Content = "▶";
        }
        else
        {
            Player.Play();
            _isPlaying = true;
            PlayPauseButton.Content = "Ⅱ";
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        Player.Stop();
        _isPlaying = false;
        PlayPauseButton.Content = "▶";
        ProgressSlider.Value = 0;
        CurrentTimeText.Text = "0:00";
    }

    private void Previous_Click(object sender, RoutedEventArgs e)
    {
        if (_tracks.Count == 0) return;
        PlayTrack(_currentIndex <= 0 ? _tracks.Count - 1 : _currentIndex - 1);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_tracks.Count == 0) return;
        PlayTrack(_currentIndex >= _tracks.Count - 1 ? 0 : _currentIndex + 1);
    }

    private void Player_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (Player.NaturalDuration.HasTimeSpan)
        {
            var duration = Player.NaturalDuration.TimeSpan;
            ProgressSlider.Maximum = Math.Max(1, duration.TotalSeconds);
            DurationText.Text = FormatTime(duration);
        }
        Player.Volume = VolumeSlider.Value;
    }

    private void Player_MediaEnded(object sender, RoutedEventArgs e)
    {
        _isPlaying = false;
        Next_Click(sender, e);
    }

    private void Player_MediaFailed(object sender, ExceptionRoutedEventArgs e)
    {
        _isPlaying = false;
        PlayPauseButton.Content = "▶";
        ShowPlaybackError(e.ErrorException?.Message ?? "Windows could not decode this audio file.");
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Player is not null)
            Player.Volume = VolumeSlider.Value;
    }

    private void ProgressSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _isSeeking = true;

    private void ProgressSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Player.NaturalDuration.HasTimeSpan)
            Player.Position = TimeSpan.FromSeconds(ProgressSlider.Value);
        _isSeeking = false;
    }

    private void ProgressSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isSeeking || CurrentTimeText is null) return;
        CurrentTimeText.Text = FormatTime(TimeSpan.FromSeconds(ProgressSlider.Value));
    }

    private void UpdateProgress()
    {
        if (_isSeeking || !Player.NaturalDuration.HasTimeSpan) return;
        var position = Player.Position;
        ProgressSlider.Value = Math.Clamp(position.TotalSeconds, ProgressSlider.Minimum, ProgressSlider.Maximum);
        CurrentTimeText.Text = FormatTime(position);
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h:mm:ss") : time.ToString(@"m:ss");

    private void ShowPlaybackError(string message)
    {
        MessageBox.Show(this,
            $"PulsePlayer couldn't play this file. The format may not be supported by Windows.\n\nDetails: {message}",
            "Playback error", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    protected override void OnClosed(EventArgs e)
    {
        _timer.Stop();
        Player.Stop();
        Player.Close();
        base.OnClosed(e);
    }
}

public sealed class TrackItem
{
    public string Path { get; }
    public string Title { get; }
    public string FileName { get; }

    public TrackItem(string path)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        Title = System.IO.Path.GetFileNameWithoutExtension(path);
    }
}
