using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace SmlApp.Services;

/// <summary>
/// NTFS ACL 防篡改（低成本方案）。
///
/// 把安装目录与数据目录收紧为：Administrators / SYSTEM 完全控制，普通用户只读+执行。
/// 目的：挡住"小白 + 简单脚本"级别的篡改——标准用户改不了 config.json（关策略/关退出保护）、
/// 删不掉 otp-codes.json、替换不了 core/mihomo.exe，也跑不了 icacls/takeown（需要管理员）。
///
/// 明确的边界（不夸大）：
/// - 管理员（含学生拿到管理员账户）可以 takeown + icacls 重置权限，或直接停进程/改注册表，本方案防不住；
/// - 安全模式、离线挂载磁盘同理；
/// - 只在安装版（HKLM 有安装标记）启用，开发版/绿色版不动，避免锁死开发目录。
///
/// 可重复执行：每次启动做一次轻量检查，发现被放宽（例如被管理员改回）就整树修复。
/// </summary>
public static class AclGuard
{
    /// <summary>判定"普通用户不该有的写类权限"。Modify 是复合值，按位与可覆盖 Write/Delete。</summary>
    private const FileSystemRights WriteLikeRights =
        FileSystemRights.Write |
        FileSystemRights.Modify |
        FileSystemRights.Delete |
        FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions |
        FileSystemRights.TakeOwnership |
        FileSystemRights.AppendData |
        FileSystemRights.WriteExtendedAttributes;

    /// <summary>启动时调用：安装版若尚未加固或已被放宽，则整树重新收紧。</summary>
    public static void EnsureProtected()
    {
        if (!UninstallService.IsProvisioned)
        {
            LogService.Default.Info("acl", "未检测到安装标记，跳过 ACL 加固（开发版/绿色版）");
            return;
        }

        var targets = new List<string>();
        var installDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        targets.Add(installDir);

        // 数据目录通常在安装目录内（随继承生效）；被 SMLAPP_DATA 指到别处时单独加固。
        var dataDir = Path.GetFullPath(AppPaths.DataRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (!IsUnder(dataDir, installDir))
            targets.Add(dataDir);

        var hardened = 0;
        foreach (var dir in targets)
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if (!info.Exists) continue;
                if (!NeedsProtection(info)) continue;

                HardenTree(info);
                hardened++;
                LogService.Default.Info("acl", $"已加固 NTFS 权限: {dir}");
            }
            catch (Exception ex)
            {
                // 加固失败绝不能影响程序启动，只记录。
                LogService.Default.Error("acl", $"加固失败（继续运行）: {dir}", ex);
            }
        }

        if (hardened == 0)
            LogService.Default.Info("acl", "NTFS 权限已是加固状态，跳过");
    }

    private static void HardenTree(DirectoryInfo root)
    {
        ApplyDirectory(root);

        foreach (var dir in root.EnumerateDirectories("*", SearchOption.AllDirectories))
        {
            try { ApplyDirectory(dir); }
            catch (Exception ex) { LogService.Default.Warn("acl", $"目录 ACL 设置失败: {dir.FullName} - {ex.Message}"); }
        }

        foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            try { ApplyFile(file); }
            catch (Exception ex) { LogService.Default.Warn("acl", $"文件 ACL 设置失败: {file.FullName} - {ex.Message}"); }
        }
    }

    /// <summary>目录：断开继承，显式规则同时作用于自身与新建子项。</summary>
    private static void ApplyDirectory(DirectoryInfo dir)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddRules(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        dir.SetAccessControl(security);
    }

    /// <summary>已有文件：显式规则，不继承（目录规则只对新建项自动生效）。</summary>
    private static void ApplyFile(FileInfo file)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddRules(security, InheritanceFlags.None);
        file.SetAccessControl(security);
    }

    private static void AddRules(FileSystemSecurity security, InheritanceFlags inheritance)
    {
        // 管理员与 SYSTEM：完全控制（程序自身以管理员运行，需要写 data、日志与内核工作目录）
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));

        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));

        // 普通用户：只读 + 执行（能运行程序、读取配置，但改不了、删不了）
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));

        // 域账户同样只读（Users 不一定覆盖域用户）
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
    }

    /// <summary>轻量检查：继承未断开，或普通用户仍带写权限，就认为需要加固。</summary>
    private static bool NeedsProtection(DirectoryInfo dir)
    {
        try
        {
            var acl = dir.GetAccessControl(AccessControlSections.Access);
            if (!acl.AreAccessRulesProtected) return true;

            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (rule.IdentityReference is not SecurityIdentifier sid) continue;
                if (!IsUnprivileged(sid)) continue;
                if ((rule.FileSystemRights & WriteLikeRights) != 0) return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            LogService.Default.Warn("acl", $"读取 ACL 失败，按需加固: {dir.FullName} - {ex.Message}");
            return true;
        }
    }

    private static bool IsUnprivileged(SecurityIdentifier sid)
        => sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid)
           || sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid)
           || sid.IsWellKnown(WellKnownSidType.WorldSid)
           || sid.IsWellKnown(WellKnownSidType.InteractiveSid);

    private static bool IsUnder(string path, string parent)
    {
        var p = parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var c = path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }
}
