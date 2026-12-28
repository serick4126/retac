using System.Diagnostics;
using ReTAC.Domain.Tools;

namespace ReTAC.App;

/// <summary>
/// R-73: 動いている外部ツール 1 件と、強制終了の印。画面と実行の流れが別のスレッドから触るので、ロックもここに置く。
/// どの操作も、渡されたプロセスが今の 1 件のときだけ働く（確認している間に次の 1 件へ進んでいても、印を付け違えない）。
/// </summary>
internal sealed class RunningTool
{
    private readonly object _gate = new();
    private Process? _process;
    private LaunchRequest? _request;
    private bool _killRequested;

    public void Start(Process process, LaunchRequest request)
    {
        lock (_gate) (_process, _request, _killRequested) = (process, request, false);
    }

    /// <summary>その要求が今も動いていればプロセス。</summary>
    public Process? Find(LaunchRequest request)
    {
        lock (_gate) return ReferenceEquals(_request, request) ? _process : null;
    }

    public bool TryMarkKill(Process process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process)) return false;
            _killRequested = true;
            return true;
        }
    }

    public void UnmarkKill(Process process)
    {
        lock (_gate) if (ReferenceEquals(_process, process)) _killRequested = false;
    }

    /// <returns>強制終了だったか</returns>
    public bool End(Process process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process)) return false;
            var killed = _killRequested;
            (_process, _request, _killRequested) = (null, null, false);
            return killed;
        }
    }
}
