using System.IO;
using SmlApp.Models;

namespace SmlApp.Services;

/// <summary>拦截记录的内存列表 + 落盘。上限 1000 条，超出丢弃最旧的。</summary>
public sealed class RecordStore
{
    private const int MaxRecords = 1000;
    private readonly LogService _log = LogService.Default;
    private readonly List<BlockRecord> _records = new();
    private readonly object _gate = new();

    /// <summary>拦截记录的只读快照。每次访问返回副本，避免界面遍历时后台线程正在插入。</summary>
    public IReadOnlyList<BlockRecord> Records => Snapshot();

    public event EventHandler<BlockRecord>? Added;
    public event EventHandler? Cleared;

    public void Load()
    {
        try
        {
            if (!File.Exists(AppPaths.RecordsFile)) return;
            var json = File.ReadAllText(AppPaths.RecordsFile);
            var list = Json.Deserialize<List<BlockRecord>>(json);
            if (list is null) return;

            lock (_gate)
            {
                _records.Clear();
                _records.AddRange(list.OrderByDescending(r => r.At).Take(MaxRecords));
            }
        }
        catch (Exception ex)
        {
            _log.Error("records", "读取拦截记录失败", ex);
        }
    }

    public void Add(BlockRecord record)
    {
        // 调用方是多条后台线程（进程管控轮询、代理、虚拟网卡、AI 巡检），
        // 而 List<T> 不是线程安全的：并发 Insert 会抛 IndexOutOfRange/破坏内部数组，
        // 异常冒到后台线程会让整个扫描循环退出，表现为管控悄悄失效甚至进程卡住。
        lock (_gate)
        {
            _records.Insert(0, record);
            while (_records.Count > MaxRecords)
                _records.RemoveAt(_records.Count - 1);
            PersistNoLock();
        }

        try
        {
            Added?.Invoke(this, record);
        }
        catch
        {
            // 忽略
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
            PersistNoLock();
        }

        try
        {
            Cleared?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 忽略
        }
    }

    /// <summary>返回当前记录的线程安全快照，供界面刷新使用（不要在锁外遍历内部列表）。</summary>
    public IReadOnlyList<BlockRecord> Snapshot()
    {
        lock (_gate)
        {
            return _records.ToList();
        }
    }

    private void PersistNoLock()
    {
        try
        {
            var snapshot = Json.Serialize(_records);
            var temp = AppPaths.RecordsFile + ".tmp";
            File.WriteAllText(temp, snapshot);
            if (File.Exists(AppPaths.RecordsFile))
                File.Replace(temp, AppPaths.RecordsFile, null);
            else
                File.Move(temp, AppPaths.RecordsFile);
        }
        catch (Exception ex)
        {
            _log.Warn("records", "写入拦截记录失败: " + ex.Message);
        }
    }
}
