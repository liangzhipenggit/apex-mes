using System.Security.Cryptography;
using Mes.BLL;
using Mes.DAL;
using Mes.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Mes.Collector;

public sealed record Operator(string Name, List<string> Permissions)
{
    public bool Has(string permission) => Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);
    public void Require(params string[] permissions)
    {
        if (!permissions.All(Has)) throw new UnauthorizedAccessException();
    }
}

public sealed class Access(IMemoryCache sessions)
{
    private sealed record Login(long Id, string Name);

    public async Task<string> LoginAsync(Credentials credentials)
    {
        var user = await AuthService.VerifyAccountAsync(credentials.Account, credentials.Password);
        if (user is not { Enabled: true }) throw new UnauthorizedAccessException();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        sessions.Set(token, new Login(user.Id, user.UserName), TimeSpan.FromMinutes(30));
        return token;
    }

    private static string Token(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
    }

    public void Logout(HttpContext context) => sessions.Remove(Token(context));

    public async Task<Operator> AuthorizeAsync(HttpContext context, params string[] required)
    {
        if (!sessions.TryGetValue<Login>(Token(context), out var login) || login == null)
            throw new BadHttpRequestException("请重新登录采集服务。", 401);
        var user = await SqlSugarSetup.Db.Queryable<SysUser>()
            .Where(u => u.Id == login.Id && u.Enabled && !u.IsDeleted).FirstAsync();
        if (user == null || user.UserName != login.Name) throw new UnauthorizedAccessException();
        var (permissions, _) = await new RbacService().LoadForUserAsync(user.Id);
        var actor = new Operator(login.Name, permissions);
        actor.Require(required);
        return actor;
    }

    public static async Task<string> ApproveAsync(Credentials approver)
    {
        var account = approver.Account.Trim();
        var result = await new AuthService().VerifyElevationAsync(account, approver.Password, Industrial.Elevate);
        if (!result.Success) throw new UnauthorizedAccessException();
        return account;
    }
}
