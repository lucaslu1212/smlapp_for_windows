using System.IO;
using SmlApp.Models;

namespace SmlApp.Services;

/// <summary>拦截记录的内存列表 + 落盘。上限 1000 条，超出丢弃最旧的。</summary>
public sealed class RecordStore
{
    private const int MaxRecords = 1000;
    private readonly LogService _log = LogService.Default;
    private readonly List<BlockRecord> _records = new();

    public IReadOnlyList<BlockRecord> Records => _records;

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

            _records.Clear();
            _records.AddRange(list.OrderByDescending(r => r.At).Take(MaxRecords));
        }
        catch (Exception ex)
        {
            _log.Error("records", "读取拦截记录失败", ex);
        }
    }

    public void Add(BlockRecord record)
    {
        _records.Insert(0, record);
        while (_records.Count > MaxRecords)
            _records.RemoveAt(_records.Count - 1);

        Persist();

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
        _records.Clear();
        Persist();
        try
        {
            Cleared?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 忽略
        }
    }

    private void Persist()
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
