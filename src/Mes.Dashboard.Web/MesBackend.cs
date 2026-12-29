using Mes.BLL;
using Mes.DAL;
using Mes.Models;

namespace Mes.Dashboard.Web;

internal sealed record SessionUser(long Id, string Name, DateTime? Updated);

internal interface IDashboardBackend
{
    Task<SessionUser?> VerifyAsync(string account, string password);
    Task<List<string>?> PermissionsAsync(SessionUser user);
    Task<List<DashboardInfo>> PublishedAsync(List<string> permissions);
    Task<DashboardSnapshot> SnapshotAsync(List<string> permissions, Guid id, CancellationToken ct);
}

internal sealed class MesBackend : IDashboardBackend
{
    public async Task<SessionUser?> VerifyAsync(string account, string password)
    {
        var user = await AuthService.VerifyAccountAsync(account, password);
        return user is { Enabled: true } ? new SessionUser(user.Id, user.UserName, user.UpdateTime) : null;
    }

    public async Task<List<string>?> PermissionsAsync(SessionUser user)
    {
        var current = await SqlSugarSetup.Db.Queryable<SysUser>()
            .Where(u => u.Id == user.Id && u.Enabled && !u.IsDeleted)
            .FirstAsync();
        if (current == null || current.UserName != user.Name || current.UpdateTime != user.Updated)
            return null;

        var (codes, _) = await new RbacService().LoadForUserAsync(user.Id);
        return codes;
    }

    public Task<List<DashboardInfo>> PublishedAsync(List<string> permissions) =>
        new DashboardService(false, permissions).PublishedAsync();

    public Task<DashboardSnapshot> SnapshotAsync(List<string> permissions, Guid id, CancellationToken ct) =>
        new DashboardService(false, permissions).SnapshotAsync(id, ct);
}
