using System.Windows.Media;

namespace NovelReader.Services.Tts;

/// <summary>
/// 逐句合成 + 播放。当前句合成完成后才开始播放，保证高亮和声音同步。
/// 使用 WPF 自带 MediaPlayer，不引入 NAudio / FFmpeg。
/// </summary>
public sealed class TtsPlaybackController : IDisposable
{
    private readonly TtsSynthesizer _synth = new();
    private readonly MediaPlayer _player = new();
    private readonly SemaphoreSlim _playGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private IReadOnlyList<TtsSegment> _segments = Array.Empty<TtsSegment>();
    private string _narrator = TtsVoiceCatalog.DefaultNarrator;
    private double _speed = 1.0;
    private bool _multiRole = true;
    private bool _paused;
    private int _index;

    public event Action<TtsSegment>? SegmentStarted;
    public event Action? ChapterFinished;
    public event Action? StateChanged;
    public event Action<string>? StatusChanged;

    public bool IsPlaying => _runTask is { IsCompleted: false } && !_paused;
    public bool IsPaused => _paused;
    public bool IsActive => _runTask is { IsCompleted: false };
    public int CurrentIndex => _index;

    public TtsPlaybackController()
    {
        _synth.Notice += message => StatusChanged?.Invoke(message);
        _player.Volume = 1.0;
    }

    public void Play(IReadOnlyList<TtsSegment> segments, int startIndex, string narrator,
        double speed, bool multiRole)
    {
        Stop();
        if (segments.Count == 0) return;

        _segments = segments;
        _narrator = narrator;
        _speed = speed;
        _multiRole = multiRole;
        _paused = false;
        _index = Math.Clamp(startIndex, 0, segments.Count - 1);
        _cts = new CancellationTokenSource();
        _runTask = RunAsync(_index, _cts.Token);
        StateChanged?.Invoke();
    }

    public void Pause()
    {
        if (!IsActive || _paused) return;
        _paused = true;
        try { _player.Pause(); } catch { }
        StateChanged?.Invoke();
    }

    public void Resume()
    {
        if (!IsActive || !_paused) return;
        _paused = false;
        try { _player.Play(); } catch { }
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        _cts?.Dispose();
        _cts = null;
        _paused = false;
        try { _player.Stop(); _player.Close(); } catch { }
        _runTask = null;
        StateChanged?.Invoke();
    }

    public void Skip(int delta)
    {
        if (_segments.Count == 0) return;
        int next = Math.Clamp(_index + delta, 0, _segments.Count - 1);
        Play(_segments, next, _narrator, _speed, _multiRole);
    }

    private async Task RunAsync(int startIndex, CancellationToken ct)
    {
        bool playedAny = false;
        bool hadError = false;
        try
        {
            for (int i = startIndex; i < _segments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                _index = i;
                var segment = _segments[i];

                while (_paused) await Task.Delay(80, ct).ConfigureAwait(true);
                StatusChanged?.Invoke($"正在合成第 {i + 1} / {_segments.Count} 句…");

                string path;
                try
                {
                    path = await _synth.GetAudioAsync(segment, _narrator, _speed, ct).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (TtsUnavailableException ex)
                {
                    StatusChanged?.Invoke(ex.Message);
                    return;
                }
                catch (Exception ex)
                {
                    hadError = true;
                    StatusChanged?.Invoke("第 " + (i + 1) + " 句合成失败：" + ex.Message);
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                while (_paused) await Task.Delay(80, ct).ConfigureAwait(true);

                SegmentStarted?.Invoke(segment);
                StatusChanged?.Invoke($"{i + 1} / {_segments.Count} · {segment.DisplayRole}");
                _ = PrefetchAsync(i + 1, ct);

                bool ok = await PlayFileAsync(path, ct).ConfigureAwait(true);
                if (!ok) hadError = true;
                else playedAny = true;
            }

            if (!ct.IsCancellationRequested && playedAny && !hadError)
                ChapterFinished?.Invoke();
            else if (!ct.IsCancellationRequested && !playedAny)
                StatusChanged?.Invoke("朗读没有成功，请检查网络或系统语音");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("朗读中断：" + ex.Message);
        }
        finally
        {
            if (_cts?.Token == ct)
            {
                _paused = false;
                _runTask = null;
                StateChanged?.Invoke();
            }
        }
    }

    private async Task<bool> PlayFileAsync(string path, CancellationToken ct)
    {
        try { await _playGate.WaitAsync(ct).ConfigureAwait(true); }
        catch (OperationCanceledException) { return false; }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnEnded(object? sender, EventArgs e) => tcs.TrySetResult(true);
        void OnFailed(object? sender, ExceptionEventArgs e) =>
            tcs.TrySetException(e.ErrorException ?? new InvalidOperationException("音频播放失败"));

        _player.MediaEnded += OnEnded;
        _player.MediaFailed += OnFailed;
        try
        {
            _player.Open(new Uri(path, UriKind.Absolute));
            if (!_paused) _player.Play();

            using var reg = ct.Register(() =>
            {
                try { _player.Stop(); } catch { }
                tcs.TrySetCanceled();
            });

            await tcs.Task.ConfigureAwait(true);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("音频播放失败：" + ex.Message);
            return false;
        }
        finally
        {
            _player.MediaEnded -= OnEnded;
            _player.MediaFailed -= OnFailed;
            try { _player.Close(); } catch { }
            _playGate.Release();
        }
    }

    private async Task PrefetchAsync(int start, CancellationToken ct)
    {
        try
        {
            for (int i = start; i < Math.Min(start + 2, _segments.Count); i++)
            {
                if (ct.IsCancellationRequested) return;
                await _synth.GetAudioAsync(_segments[i], _narrator, _speed, ct).ConfigureAwait(false);
            }
        }
        catch { /* 预取失败不影响当前播放 */ }
    }

    public void Dispose()
    {
        Stop();
        _player.Close();
    }
}
