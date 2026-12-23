using System.Text;

namespace ShimmerChatBuiltin.Shell;

internal sealed record ShellOutputSnapshot(string Text, long TotalChars, bool Truncated);

/// <summary>
/// 持续读取并保留前 N 个字符的输出容器。与一次性 ReadToEnd 不同，它在进程仍运行时也能
/// 提供“目前已经收到的输出”，用于超时后把半截结果交给 AI；后续剩余输出继续丢弃/计数。
/// </summary>
internal sealed class ShellOutputCapture
{
    private readonly int _maxChars;
    private readonly object _gate = new();
    private readonly StringBuilder _text = new();
    private long _totalChars;
    private bool _truncated;

    public ShellOutputCapture(int maxChars)
    {
        _maxChars = maxChars;
    }

    public async Task ReadLoopAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                int read = await reader.ReadAsync(buffer.AsMemory());
                if (read == 0)
                    break;

                lock (_gate)
                {
                    _totalChars += read;
                    if (_text.Length < _maxChars)
                    {
                        int take = Math.Min(read, _maxChars - _text.Length);
                        _text.Append(buffer, 0, take);
                        if (take < read)
                            _truncated = true;
                    }
                    else
                    {
                        _truncated = true;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 进程退出/被取消后宿主会释放流，这是预期结束路径；已捕获内容仍以当前快照为准。
        }
    }

    public ShellOutputSnapshot Snapshot()
    {
        lock (_gate)
            return new ShellOutputSnapshot(_text.ToString(), _totalChars, _truncated);
    }
}
