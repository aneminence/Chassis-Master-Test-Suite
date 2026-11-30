using System.Windows;
using System.Windows.Controls;
using Chassis_Master_Test_Suite.Localization;
using Chassis_Master_Test_Suite.Recorder;
using Chassis_Master_Test_Suite.Session;

namespace Chassis_Master_Test_Suite;

public partial class MainWindow
{
    // Serializes the sample's enrichment + append with a user's run boundary.
    private readonly object _liveSegmentGate = new();
    private OnlineCapture _currentCapture = new();
    private bool HasLiveCapture
    {
        get
        {
            lock (_liveSegmentGate) return _currentCapture.HasSamples;
        }
    }

    private int _captureNumber;
    private bool _segmentClockActive;
    private bool _savingCapture;

    private void RecordAgainButton_Click(object sender, RoutedEventArgs e)
    {
        if (!EndLiveSegment(enterOffline: false)) return;

        ClearPlotCursors();
        _measureRegionStartX = null;
        MarkRegionButton.Content = Loc.T("Curves.MarkRegion");
        InvalidateGateXCache();
        if (FollowMinuteCheckBox.IsChecked != true) XAxisAutoScaleCheckBox.IsChecked = true;
        TestResultsPanelControl.StartNewLiveSegment();
        RefreshAllPlots(force: true);
        UpdateNumericDisplay();
        UpdateElapsedText();
        RecordAgainButton.IsEnabled = HasLiveCapture;
    }

    private bool EndLiveSegment(bool enterOffline)
    {
        OnlineCapture completed;
        lock (_liveSegmentGate)
        {
            var wasLive = !_isOfflineMode && !_historyOfflineMode;
            if (enterOffline)
            {
                _isOfflineMode = true;
                _segmentClockActive = false;
            }
            if (!wasLive) return false;
            if (!_currentCapture.HasSamples) return false;
            completed = _currentCapture;
            _currentCapture = new OnlineCapture();
            _sampleHistory.Clear();
            _liveVehicleEnrich.Clear();
            _liveRoster.ResetSamples();
            _liveSessionOriginMs = null;
            _livePreviousSample = null;
            _liveDistanceM = 0;
            _latestSample = null;
            _segmentClockActive = !enterOffline;
        }

        var name = Loc.T("Capture.Run", ++_captureNumber);
        completed.AddTo(_offlineFiles, name, SessionMetadata.Current.Clone());
        UpdatePendingCaptureCount();
        return true;
    }

    private void UpdatePendingCaptureCount()
    {
        var count = _offlineFiles.Files.Count(f => f.IsUnsavedCapture);
        OfflineModeButton.Content = count == 0 ? Loc.T("Toolbar.Offline") : Loc.T("Capture.OfflineCount", count);
    }

    private bool ConfirmDiscardCaptures(int count) => count == 0 ||
        MessageBox.Show(this, Loc.T("Capture.ConfirmDiscard", count), Loc.T("Capture.Discard"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void SaveCaptureButton_Click(object sender, RoutedEventArgs e)
    {
        if (_savingCapture || sender is not Button { Tag: Guid id }) return;
        var entry = _offlineFiles.Files.FirstOrDefault(f => f.Id == id && f.IsUnsavedCapture);
        if (entry is null) return;
        var stamp = DateTimeOffset.FromUnixTimeMilliseconds(entry.Samples[0].Timestamp).ToLocalTime();
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("Capture.Save"),
            Filter = "VBO (*.vbo)|*.vbo",
            DefaultExt = ".vbo",
            FileName = $"CMTS_{stamp:yyyyMMdd_HHmmss}_{MultiDeviceRecordingSession.SanitizeFileToken(entry.DisplayName)}.vbo"
        };
        if (dialog.ShowDialog(this) != true) return;
        if (_offlineFiles.Files.Any(f => string.Equals(f.FilePath, dialog.FileName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, Loc.T("Capture.FileInUse"), dialog.Title);
            return;
        }

        _savingCapture = true;
        IsEnabled = false;
        try
        {
            await SaveCaptureAsync(entry, dialog.FileName);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"{Loc.T("Capture.SaveError")}\n{error.Message}", dialog.Title,
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _savingCapture = false;
            IsEnabled = true;
        }
    }

    private async Task SaveCaptureAsync(OfflineFileEntry entry, string destination)
    {
        await Task.Run(() => VboRecorder.SaveCaptureAsync(destination, entry));
        _offlineFiles.UpdateIdentity(entry.Id, destination);
        RebuildOfflineFileChips();
        UpdateOfflineFileStatusLabels();
        UpdatePendingCaptureCount();
        SaveSessionMemory();
    }
}
