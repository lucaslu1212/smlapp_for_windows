using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using SmlApp.Models;

namespace SmlApp.Services;

/// <summary>验证通过后返回的授权信息，供界面展示与记录。</summary>
public sealed class OtpGrant
{
    public string OtpId { get; init; } = string.Empty;
    public string IssuedBy { get; init; } = string.Empty;
    public string? Note { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// 一次性密码（教师授权码）守卫。
///
/// 设计要点：
/// - 明文密码只存在于教师端（小程序/网页），本机只保存 SHA-256 哈希，磁盘被翻看也无法还原；
/// - 密码由服务器提前下发（otp.sync），断网时也能校验；
/// - 每个密码按 maxUses 限制次数，用完即烧毁；
/// - 所有使用（含失败尝试）进入待上报队列，恢复联网后由 AppRuntime 上报服务器核销并审计；
/// - 连续输错 5 次锁定 60 秒，防止现场穷举。
/// </summary>
public sealed class OtpGuard
{
    private const int MaxConsecutiveFailures = 5;
    private const int LockoutSeconds = 60;
    private const int MaxPendingUsages = 200;

    private readonly SettingsStore _settings;
    private readonly LogService _log = LogService.Default;
    private readonly object _gate = new();
    private readonly List<StoredCode> _codes = new();
    private readonly List<OtpUsagePayload> _pending = new();

    private int _failures;
    private DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;

    public event EventHandler? Changed;
    public event EventHandler<OtpUsagePayload>? UsageRecorded;

    public OtpGuard(SettingsStore settings) => _settings = settings;

    public int AvailableCount
    {
        get
        {
            lock (_gate)
            {
                PruneExpiredNoLock();
                return _codes.Count(c => c.UsedCount < Math.Max(1, c.MaxUses));
            }
        }
    }

    public bool HasValidCodes => AvailableCount > 0;

    /// <summary>剩余锁定秒数；0 表示未锁定。</summary>
    public int LockedRemainingSeconds
    {
        get
        {
            var remaining = _lockedUntil - DateTimeOffset.UtcNow;
            return remaining > TimeSpan.Zero ? (int)remaining.TotalSeconds : 0;
        }
    }

    public string StatusText
    {
        get
        {
            var count = AvailableCount;
            if (LockedRemainingSeconds > 0)
                return $"一次性密码：可用 {count} 个 · 已锁定（{LockedRemainingSeconds}s）";
            return count > 0
                ? $"一次性密码：可用 {count} 个"
                : "一次性密码：无可用（请教师在教师端生成，联网后自动同步）";
        }
    }

    /// <summary>把输入归一化：去掉空白与连字符后转大写。与 API.md 规范一致，服务器端须用同一算法生成哈希。</summary>
    public static string NormalizeCode(string input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (char.IsWhiteSpace(ch) || ch == '-') continue;
            sb.Append(ch);
        }
        return sb.ToString().ToUpperInvariant();
    }

    /// <summary>归一化后字符串的 SHA-256 小写十六进制哈希。</summary>
    public static string HashNormalized(string normalized)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();

    public void Load()
    {
        lock (_gate)
        {
            _codes.Clear();
            _pending.Clear();

            try
            {
                if (File.Exists(AppPaths.OtpCodesFile))
                {
                    var file = Json.Deserialize<OtpCodesFile>(File.ReadAllText(AppPaths.OtpCodesFile));
                    if (file?.Codes is { } codes)
                        _codes.AddRange(codes.Where(c => c is not null && !string.IsNullOrWhiteSpace(c.OtpId) && !string.IsNullOrWhiteSpace(c.Hash)));
                }

                if (File.Exists(AppPaths.OtpUsageFile))
                {
                    var file = Json.Deserialize<OtpUsageFile>(File.ReadAllText(AppPaths.OtpUsageFile));
                    if (file?.Usages is { } usages)
                        _pending.AddRange(usages.Where(u => u is not null && !string.IsNullOrWhiteSpace(u.UsageId)));
                }

                PruneExpiredNoLock();
            }
            catch (Exception ex)
            {
                _log.Error("otp", "读取一次性密码存储失败", ex);
            }
        }

        RaiseChanged();
    }

    /// <summary>
    /// 应用服务器下发的密码集。replace=true 时以服务器为准清空本地；否则按 otpId 合并覆盖。
    /// 返回应用后的可用数量。
    /// </summary>
    public int ApplySync(OtpSyncPayload payload)
    {
        if (payload is null) throw new ArgumentNullException(nameof(payload));

        int available;
        (string Codes, string Usages) persist;
        lock (_gate)
        {
            if (payload.Replace)
                _codes.Clear();

            foreach (var code in payload.Codes)
            {
                if (code is null || string.IsNullOrWhiteSpace(code.OtpId) || string.IsNullOrWhiteSpace(code.Hash)) continue;

                // 已存在的同一 otpId：以服务器下发的最新定义为准，但保留本地已用次数
                var existing = _codes.FirstOrDefault(c => string.Equals(c.OtpId, code.OtpId, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    existing.Hash = code.Hash.Trim().ToLowerInvariant();
                    existing.ExpiresAt = code.ExpiresAt;
                    existing.IssuedBy = code.IssuedBy ?? string.Empty;
                    existing.Note = code.Note;
                    existing.MaxUses = Math.Max(1, code.MaxUses);
                }
                else
                {
                    _codes.Add(new StoredCode
                    {
                        OtpId = code.OtpId,
                        Hash = code.Hash.Trim().ToLowerInvariant(),
                        ExpiresAt = code.ExpiresAt,
                        IssuedBy = code.IssuedBy ?? string.Empty,
                        Note = code.Note,
                        MaxUses = Math.Max(1, code.MaxUses),
                        UsedCount = 0,
                    });
                }
            }

            PruneExpiredNoLock();
            available = _codes.Count(c => c.UsedCount < Math.Max(1, c.MaxUses));
            persist = SerializeNoLock();
        }

        // 写盘与事件都在锁外：UI 线程每秒会读 StatusText（取同一把锁），
        // 而在锁内做两次 File.Replace 时，只要磁盘慢（杀软扫描、机械盘、被 ACL 收紧的目录），
        // 界面就会每秒被卡一下，累积起来就是「程序发卡」。
        PersistSnapshot(persist);
        _log.Info("otp", $"一次性密码已同步，可用 {available} 个");
        RaiseChanged();
        return available;
    }

    /// <summary>
    /// 校验并消费一次性密码。成功返回授权信息并把使用记录加入待上报队列；失败返回 null 并计数（触发锁定）。
    /// </summary>
    public OtpGrant? VerifyAndConsume(string input, string action)
    {
        var normalized = NormalizeCode(input ?? string.Empty);
        if (normalized.Length == 0) return null;

        OtpGrant? grant = null;
        OtpUsagePayload? recorded = null;
        var lockedMessage = (string?)null;
        (string Codes, string Usages) persist = (string.Empty, string.Empty);

        lock (_gate)
        {
            if (LockedRemainingSeconds > 0) return null;

            PruneExpiredNoLock();
            var hash = HashNormalized(normalized);

            var match = _codes.FirstOrDefault(c =>
                c.UsedCount < Math.Max(1, c.MaxUses) &&
                string.Equals(c.Hash, hash, StringComparison.Ordinal));

            if (match is not null)
            {
                match.UsedCount++;
                if (match.UsedCount >= Math.Max(1, match.MaxUses))
                    _codes.Remove(match);

                recorded = new OtpUsagePayload
                {
                    UsageId = Guid.NewGuid().ToString("N")[..12],
                    OtpId = match.OtpId,
                    UsedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Action = action,
                    Result = "success",
                    AttemptHash = null,
                };

                AppendPendingNoLock(recorded);
                persist = SerializeNoLock();
                _failures = 0;

                grant = new OtpGrant
                {
                    OtpId = match.OtpId,
                    IssuedBy = match.IssuedBy,
                    Note = match.Note,
                    ExpiresAt = DateTimeOffset.FromUnixTimeMilliseconds(match.ExpiresAt),
                };
            }
            else
            {
                // 失败：记录尝试哈希（供教师端比对是否用了过期码），计数并在连续失败后锁定
                _failures++;
                recorded = new OtpUsagePayload
                {
                    UsageId = Guid.NewGuid().ToString("N")[..12],
                    OtpId = string.Empty,
                    UsedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Action = action,
                    Result = "failed",
                    AttemptHash = hash,
                };

                AppendPendingNoLock(recorded);

                if (_failures >= MaxConsecutiveFailures)
                {
                    _lockedUntil = DateTimeOffset.UtcNow.AddSeconds(LockoutSeconds);
                    _failures = 0;
                    lockedMessage = $"连续输错 {MaxConsecutiveFailures} 次，一次性密码输入锁定 {LockoutSeconds} 秒";
                }

                persist = SerializeNoLock();
            }
        }

        // 事件与写盘都在锁外：订阅方会切到 UI 线程回读 StatusText/AvailableCount（重新取 _gate），
        // 若持锁时同步等待 UI，就会形成「调用方等 UI、UI 等锁」的死锁（表现为输入密码后整窗卡死）。
        if (lockedMessage is not null) _log.Warn("otp", lockedMessage);
        if (persist.Codes.Length > 0) PersistSnapshot(persist);
        if (grant is not null)
            _log.Warn("otp", $"一次性密码验证通过：{action}（{grant.IssuedBy}）");
        if (recorded is not null) RaiseUsageRecorded(recorded);
        RaiseChanged();
        return grant;
    }

    /// <summary>待上报的使用记录快照（含失败尝试）。不修改队列。</summary>
    public IReadOnlyList<OtpUsagePayload> SnapshotPendingUsages()
    {
        lock (_gate)
        {
            return _pending.ToList();
        }
    }

    /// <summary>上报成功后按 usageId 移除待上报记录。</summary>
    public void MarkReported(IEnumerable<OtpUsagePayload> reported)
    {
        if (reported is null) return;

        var ids = new HashSet<string>(reported.Select(u => u.UsageId), StringComparer.Ordinal);
        var changed = false;
        (string Codes, string Usages) persist = (string.Empty, string.Empty);
        lock (_gate)
        {
            changed = _pending.RemoveAll(u => ids.Contains(u.UsageId)) > 0;
            if (changed) persist = SerializeNoLock();
        }

        // 锁外写盘 + 触发，避免与 UI 线程回读形成死锁（同 ApplySync）。
        if (changed) PersistSnapshot(persist);
        if (changed) RaiseChanged();
    }

    private void AppendPendingNoLock(OtpUsagePayload usage)
    {
        _pending.Add(usage);

        // 上限保护：先淘汰最旧的失败尝试，再淘汰最旧的记录
        while (_pending.Count > MaxPendingUsages)
        {
            var index = _pending.FindIndex(u => u.Result == "failed");
            if (index < 0) index = 0;
            _pending.RemoveAt(index);
        }
    }

    private void PruneExpiredNoLock()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _codes.RemoveAll(c => c.ExpiresAt > 0 && c.ExpiresAt <= now);
    }

    /// <summary>在锁内序列化快照（只做内存 → 字符串，不碰磁盘）。</summary>
    private (string Codes, string Usages) SerializeNoLock()
        => (Json.Serialize(new OtpCodesFile { Codes = _codes.ToList() }),
            Json.Serialize(new OtpUsageFile { Usages = _pending.ToList() }));

    /// <summary>在锁外把快照写盘，避免磁盘 IO 阻塞 UI 线程的状态读取。</summary>
    private void PersistSnapshot((string Codes, string Usages) snapshot)
    {
        if (snapshot.Codes.Length == 0) return;
        WriteFileAtomic(AppPaths.OtpCodesFile, snapshot.Codes);
        WriteFileAtomic(AppPaths.OtpUsageFile, snapshot.Usages);
    }

    private void WriteFileAtomic(string path, string content)
    {
        try
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, content);
            if (File.Exists(path))
                File.Replace(temp, path, null);
            else
                File.Move(temp, path);
        }
        catch (Exception ex)
        {
            _log.Warn("otp", "写入一次性密码存储失败: " + ex.Message);
        }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); }
        catch { /* 忽略订阅者异常 */ }
    }

    private void RaiseUsageRecorded(OtpUsagePayload usage)
    {
        try { UsageRecorded?.Invoke(this, usage); }
        catch { /* 忽略订阅者异常 */ }
    }

    // ---- 持久化模型（camelCase 与全局 Json.Options 一致）----

    private sealed class StoredCode
    {
        public string OtpId { get; set; } = string.Empty;
        public string Hash { get; set; } = string.Empty;
        public long ExpiresAt { get; set; }
        public string IssuedBy { get; set; } = string.Empty;
        public string? Note { get; set; }
        public int MaxUses { get; set; } = 1;
        public int UsedCount { get; set; }
    }

    private sealed class OtpCodesFile
    {
        public int Schema { get; set; } = 1;
        public List<StoredCode> Codes { get; set; } = new();
    }

    private sealed class OtpUsageFile
    {
        public int Schema { get; set; } = 1;
        public List<OtpUsagePayload> Usages { get; set; } = new();
    }
}
