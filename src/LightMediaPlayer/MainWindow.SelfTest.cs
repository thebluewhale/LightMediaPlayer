using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using LibVLCSharp.Shared;

namespace LightMediaPlayer;

public partial class MainWindow
{
    // Opt-in integration probe: uses the same WPF window, packaged engine and commands.
    // Invoked only by scripts/test.ps1; no separate fake playback implementation.
    private async Task RunSelfTestAsync()
    {
        var index = Array.IndexOf(_arguments, "--self-test-report");
        var report = _arguments[index + 1];
        var file = _arguments[index + 2];
        var checks = new List<object>();
        var failed = false;
        void Check(string name, bool ok, object? details = null)
        {
            checks.Add(new { name, passed = ok, details });
            AppLog.Write($"CHECK {name}: {ok}");
            if (!ok) failed = true;
        }
        async Task<bool> Until(Func<bool> predicate, int timeout = 15000)
        {
            var start = Environment.TickCount64;
            while (Environment.TickCount64 - start < timeout) { if (predicate()) return true; await Task.Delay(100); }
            return predicate();
        }
        async Task<bool> UntilStable(Func<bool> predicate, int timeout = 15000)
        {
            // LibVLC track getters may briefly report a requested track before
            // the decoder has finished switching. Require a sustained result.
            long? since = null;
            return await Until(() =>
            {
                if (!predicate()) { since = null; return false; }
                since ??= Environment.TickCount64;
                return Environment.TickCount64 - since.Value >= 200;
            }, timeout);
        }
        try
        {
            await OpenPathAsync(file);
            if (_arguments.Contains("--ts-seek-only"))
            {
                // Use a TS with two-second GOPs and at least 70 seconds of video.
                Check("ts_fast_input_and_index", await Until(() => _usingAvformat && _tsIndex != null && _player?.IsSeekable == true && _media!.Statistics.DisplayedPictures > 0));
                foreach (var (request, expected) in new[] { (65000, 66000), (10300, 10000), (65000, 66000) })
                {
                    var pictures = _media!.Statistics.DisplayedPictures;
                    var started = Environment.TickCount64;
                    SeekTo(request);
                    Check("indexed_seek_target", _seekTarget == expected, new { request, expected, actual = _seekTarget });
                    var resumed = await Until(() => _player!.Time >= expected && _player.Time < expected + 2500
                        && _media.Statistics.DisplayedPictures >= pictures + 3);
                    Check("clock_and_video_resume", resumed, new { elapsedMs = Environment.TickCount64 - started, clockMs = _player!.Time });
                }
                SeekTo(10000);
                _settings.SeekSeconds = 1;
                SeekByKey(-1, false, false);
                Check("one_second_reverse_step_advances", _seekTarget is >= 8000 and <= 9000, _seekTarget);
                SeekByKey(1, false, false);
                Check("one_second_forward_step_advances", _seekTarget == 10000, _seekTarget);
                Check("audio_decoded", _media!.Statistics.DecodedAudio > 0);
                await StopPlaybackAsync();
                Check("index_released_on_stop", _tsIndex == null && _player == null);
                return;
            }
            Check("initial_playlist_contains_only_opened_file", _queue.Count == 1 && _queue[0].Path == Path.GetFullPath(file));
            var initialGeneration = _generation;
            await MoveFileAsync(1);
            await MoveFileAsync(-1);
            Check("single_item_navigation_does_not_discover_siblings", _generation == initialGeneration && _queue.Count == 1 && !PreviousButton.IsEnabled && !NextButton.IsEnabled);
            Check("native_playback_started", await Until(() => _player?.IsPlaying == true && _player.Time > 700), _path);
            Check("video_and_audio_tracks", _player!.VideoTrackCount > 0 && _player.AudioTrackCount >= 2, new { video = _player.VideoTrackCount, audio = _player.AudioTrackCount });
            Check("duration_and_seek", _player.Length > 15000 && _player.IsSeekable, _player.Length);
            var prior = _player.Time;
            await Task.Delay(700);
            Check("playback_clock_advances", _player.Time > prior);
            Check("video_frames_displayed", await Until(() => _media!.Statistics.DisplayedPictures > 0), _media!.Statistics.DisplayedPictures);
            Check("audio_decoded", _media.Statistics.DecodedAudio > 0, _media.Statistics.DecodedAudio);
            await RunAspectRatioMenuTestsAsync(Check, Until);
            await TogglePlaybackAsync();
            Check("pause_state", await Until(() => _player!.State == VLCState.Paused));
            await Task.Delay(200);
            prior = _player!.Time;
            await Task.Delay(600);
            Check("paused_clock_stable", Math.Abs(_player.Time - prior) < 150);
            Check("pause_button_becomes_play", (string)PlayButton.Content == "\uE768");
            SeekTo(9000);
            Check("seek_while_paused", await Until(() => Math.Abs(_player!.Time - 9000) < 1600));
            await TogglePlaybackAsync();
            Check("resume_playback", await Until(() => _player!.IsPlaying));
            VolumeBar.Value = 32;
            Check("volume", await Until(() => _player!.Volume == 32), _player!.Volume);
            if (!_muted) ToggleMute();
            Check("mute", await Until(() => _player.Mute), _player.Mute);
            ToggleMute();
            Check("unmute", await Until(() => !_player.Mute), _player.Mute);
            var tracks = _player.AudioTrackDescription.Where(t => t.Id >= 0).ToArray();
            if (tracks.Length >= 2) { _player.SetAudioTrack(tracks[1].Id); Check("audio_track_selection", await Until(() => _player!.AudioTrack == tracks[1].Id)); }
            else Check("audio_track_selection", false);
            await RunSoundMenuTestsAsync(Check, UntilStable);
            var sub = Path.ChangeExtension(file, ".srt");
            if (File.Exists(sub)) await LoadSubtitleAsync(sub);
            Check("subtitle_load", await UntilStable(() => _player!.SpuDescription.Any(t => t.Id >= 0)));
            var subId = _player.SpuDescription.FirstOrDefault(t => t.Id >= 0).Id;
            _player.SetSpu(subId);
            await UntilStable(() => _player.Spu == subId);
            ToggleSubtitles();
            Check("subtitle_hide", await UntilStable(() => _player.Spu == -1));
            ToggleSubtitles();
            Check("subtitle_show", await UntilStable(() => _player!.Spu >= 0));
            await RunSubtitleMenuTestsAsync(Check, UntilStable);
            async Task PressKey(Key key)
            {
                // Routed test input still reads the desktop's live modifier state.
                if (!await Until(() => Keyboard.Modifiers == ModifierKeys.None, 5000))
                    throw new InvalidOperationException($"Cannot simulate plain {key} while {Keyboard.Modifiers} is pressed.");
                var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(this), Environment.TickCount, key) { RoutedEvent = PreviewKeyDownEvent };
                RaiseEvent(input);
                AppLog.Write($"KEY {key} handled={input.Handled} fullscreen={_fullscreen} state={WindowState}");
            }
            WindowState = WindowState.Normal;
            var before = new Rect(Left, Top, Width, Height);
            await PressKey(Key.Enter);
            await Task.Delay(300);
            Check("fullscreen", _fullscreen && TitleSlide.Child == TitleBar && ControlsSlide.Child == ControlBar && WindowState == WindowState.Maximized);
            await PressKey(Key.Enter);
            await Task.Delay(300);
            Check("fullscreen_restore", !_fullscreen && TitleBar.Visibility == Visibility.Visible && new Rect(Left, Top, Width, Height) == before);
            await PressKey(Key.Enter);
            await PressKey(Key.Escape);
            Check("fullscreen_escape_minimizes", !_fullscreen && WindowState == WindowState.Minimized && TitleBar.Visibility == Visibility.Visible);
            WindowState = WindowState.Normal;
            Check("escape_restore_bounds", new Rect(Left, Top, Width, Height) == before);
            Check("original_aspect_ratio", _player.Scale == 0 && string.IsNullOrEmpty(_player.AspectRatio));
            await StopPlaybackAsync();
            Check("stop_releases_decoder", _player == null && _stopped && SeekBar.Value == 0);
            var stoppedSound = (System.Windows.Controls.MenuItem)BuildVideoMenu().Items[3];
            Check("sound_tracks_without_player_disabled", !((System.Windows.Controls.MenuItem)stoppedSound.Items[3]).IsEnabled && ((System.Windows.Controls.MenuItem)stoppedSound.Items[0]).IsEnabled);
            var stoppedSubtitles = (System.Windows.Controls.MenuItem)BuildVideoMenu().Items[1];
            Check("subtitle_menu_without_player_disabled", stoppedSubtitles.Items.Cast<System.Windows.Controls.MenuItem>().All(item => !item.IsEnabled));
            await TogglePlaybackAsync();
            Check("restart_from_beginning", await Until(() => _player?.IsPlaying == true && _player.Time > 100), _player?.Time);
            Check("restart_position", _player!.Time < 4000);
            await OpenPathAsync(file, software: true, resume: 6000);
            Check("software_decode_reopen", await Until(() => _player?.IsPlaying == true && _player.Time >= 5500), _player?.Time);
            await RunFilterMenuTestsAsync(report, Check, Until);
            var original = _path;
            await OpenPathAsync(Path.Combine(Path.GetDirectoryName(file)!, "does-not-exist.mp4"));
            Check("missing_file_keeps_current_playback", _path == original && _player!.IsPlaying && StatusText.Text.Contains("찾을 수"));
            // Hold playback so two concurrently launched probes overlap in time.
            AppLog.Write("CONCURRENCY_START");
            await Task.Delay(3500);
            Check("independent_playback_alive", _player!.IsPlaying);
            AppLog.Write("CONCURRENCY_END");
            SeekTo(_player.Length - 1000);
            Check("end_of_file", await Until(() => _ended, 7000));
            Check("end_button_becomes_play", (string)PlayButton.Content == "\uE768");
            await TogglePlaybackAsync();
            Check("replay_after_end", await Until(() => _player?.IsPlaying == true && !_ended));
            var dir = Path.GetDirectoryName(file)!;
            var selection = new[] { Path.Combine(dir, "영상10.mp4"), Path.Combine(dir, "음악.flac"), Path.Combine(dir, "영상2.mkv") };
            await OpenFilesAsync(selection);
            Check("selection_plays_first_and_queues_in_order", _path == selection[0] && _neighbors.SequenceEqual(selection) && await Until(() => _player?.IsPlaying == true));
            foreach (var next in new[] { 1, 2, 0 })
            {
                var completedAt = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                _player!.EndReached += (_, _) => completedAt.TrySetResult(Environment.TickCount64);
                // Let the 24-second FLAC run to its natural end; its demuxer may
                // accept a near-EOF seek without reaching the last audio frames.
                if (_path != selection[1])
                {
                    await Until(() => _player?.IsSeekable == true && _player.Time > 200 && _player.Length > 1000);
                    SeekTo(_player!.Length - 750);
                }
                var advanced = await Until(() => _currentEntry == _queue[next] && _path == selection[next] &&
                    _player?.IsPlaying == true, next == 2 ? 35000 : 7000);
                Check($"playlist_eof_advances_to_index_{next}", advanced, _path);
                var elapsed = completedAt.Task.IsCompletedSuccessfully ? Environment.TickCount64 - completedAt.Task.Result : -1;
                Check($"playlist_automatic_gap_before_{next}", elapsed >= 1990, elapsed);
                if (!advanced) break;
            }
            // At EOF, Page Up must jump to the last row immediately and invalidate
            // the pending automatic move to the second row.
            await Until(() => _player?.IsSeekable == true && _player.Time > 200);
            SeekTo(_player!.Length - 750);
            Check("playlist_first_eof_waits", await Until(() => _ended && _currentEntry == _queue[0], 7000));
            var endedGeneration = _generation;
            await PressKey(Key.PageUp);
            Check("page_up_wraps_immediately", _generation != endedGeneration &&
                await Until(() => _currentEntry == _queue[^1] && _player?.IsPlaying == true));
            await Task.Delay(2200);
            Check("manual_navigation_cancels_auto_advance", _currentEntry == _queue[^1] && _player?.IsPlaying == true);
            await PressKey(Key.PageDown);
            Check("page_down_wraps_to_first", await Until(() => _currentEntry == _queue[0] && _player?.IsPlaying == true));
            await Until(() => _player?.IsSeekable == true && _player.Time > 200);
            SeekTo(_player!.Length - 750);
            Check("playlist_eof_before_stop", await Until(() => _ended, 7000));
            await StopPlaybackAsync();
            await Task.Delay(2200);
            Check("stop_cancels_auto_advance", _stopped && _player == null && _currentEntry == _queue[0]);
            ReplaceQueue([]);
            await OpenPathAsync(Path.Combine(dir, "영상2.mkv"));
            await Until(() => _player?.IsPlaying == true);
            AddPlaylistFiles([Path.Combine(dir, "영상10.mp4")]);
            Check("explicit_add_preserves_current_and_appends", _queue.Count == 2 && _queue[0].Path == _path && Path.GetFileName(_queue[1].Path) == "영상10.mp4");
            await MoveFileAsync(1);
            Check("next_file_from_explicit_playlist", Path.GetFileName(_path) == "영상10.mp4" && await Until(() => _player?.IsPlaying == true));
            await MoveFileAsync(-1);
            Check("previous_file", Path.GetFileName(_path) == "영상2.mkv" && await Until(() => _player?.IsPlaying == true));
            await OpenPathAsync(Path.Combine(dir, "음악.flac"));
            Check("audio_only_playback", await Until(() => _player?.IsPlaying == true && EmptyTitle.Text == "음악 재생" && EmptyState.Visibility == Visibility.Visible));
            await RunVideoTrackMenuTestsAsync(Path.Combine(dir, "two-video-tracks.mkv"), Check, Until);
            await OpenPathAsync(Path.Combine(dir, "sample.m3u"));
            Check("local_playlist_open", Path.GetFileName(_path) == "영상2.mkv" && _neighbors.Length == 2 && await Until(() => _player?.IsPlaying == true));
            var koreanSubtitle = Path.Combine(dir, "cp949.srt");
            var normalized = await NormalizeSubtitleAsync(koreanSubtitle);
            Check("korean_subtitle_encoding", (await File.ReadAllTextAsync(normalized)).Contains("한글 자막"));
            using (var heldSubtitle = File.Open(normalized, FileMode.Open, FileAccess.Read, FileShare.Read))
                Check("subtitle_cache_reused_while_in_use", await NormalizeSubtitleAsync(koreanSubtitle) == normalized);
            var concurrentSubtitle = Path.Combine(Path.GetDirectoryName(report)!, $"concurrent-{Environment.ProcessId}.srt");
            var subtitleText = $"1\n00:00:00,000 --> 00:00:01,000\n한글 {Guid.NewGuid():N}\n";
            await File.WriteAllTextAsync(concurrentSubtitle, subtitleText, Encoding.Unicode);
            var concurrentPaths = await Task.WhenAll(NormalizeSubtitleAsync(concurrentSubtitle), NormalizeSubtitleAsync(concurrentSubtitle));
            Check("subtitle_cache_parallel_publish", concurrentPaths[0] == concurrentPaths[1] && await File.ReadAllTextAsync(concurrentPaths[0]) == subtitleText);
            await LoadSubtitleAsync(koreanSubtitle);
            Check("external_subtitle_attachment", _externalSubtitle == koreanSubtitle);
            var settingsPath = Path.Combine(Path.GetDirectoryName(report)!, $"settings-{Environment.ProcessId}.json");
            new PlayerSettings { Volume = 43, Muted = true, Width = 880, Height = 520, Left = 40, Top = 50 }.Save(settingsPath);
            var settings = PlayerSettings.Load(settingsPath);
            Check("settings_round_trip", settings.Volume == 43 && settings.Muted && settings.Width == 880 && settings.Top == 50);
            await File.WriteAllTextAsync(settingsPath, "invalid json");
            Check("corrupt_settings_recovery", PlayerSettings.Load(settingsPath).Volume == 75);
            await RunInteractionTestsAsync(file, report, Check, Until);
            var invalid = Path.Combine(Path.GetDirectoryName(file)!, "broken.mp4");
            if (File.Exists(invalid))
            {
                await OpenPathAsync(invalid);
                Check("unsupported_file_error_and_fallback", await Until(() => _software && _stopped && StatusText.Text.Contains("지원하지")), StatusText.Text);
            }
        }
        catch (Exception ex) { failed = true; checks.Add(new { name = "exception", passed = false, details = ex.ToString() }); }
        finally
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(report))!);
            await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new { processId = Environment.ProcessId, passed = !failed, checks }, new JsonSerializerOptions { WriteIndented = true }));
            Close();
        }
    }
}
