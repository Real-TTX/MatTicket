using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;

namespace MatTicket.Services.Auth;

/// <summary>
/// Keeps the answer of Microsoft on the server for the moment between the handler and the callback page; the browser only carries a key. With
/// the groups of a person in the cookie the headers would get longer than the server accepts.
/// </summary>
public sealed class ExternalTicketStore(IMemoryCache cache) : ITicketStore
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = "entra:" + Guid.NewGuid().ToString("N");
        cache.Set(key, ticket, Lifetime);
        return Task.FromResult(key);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        cache.Set(key, ticket, Lifetime);
        return Task.CompletedTask;
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key) => Task.FromResult(cache.Get<AuthenticationTicket>(key));

    public Task RemoveAsync(string key)
    {
        cache.Remove(key);
        return Task.CompletedTask;
    }
}
