using Microsoft.Extensions.Caching.Memory;
using RepairSystem.Web.Services.Authentication;

namespace RepairSystem.Web.Tests;

[TestClass]
public sealed class SessionStoreTests
{
    [TestMethod]
    public void Save_RejectsAlreadyExpiredAccessTokenEvenWithFutureCookie()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryApiTokenSessionStore(cache);
        var now = DateTimeOffset.UtcNow;
        Assert.ThrowsExactly<ArgumentException>(() => store.Save("session", new("token", now.AddMinutes(-1), now.AddHours(8))));
    }

    [TestMethod]
    public void TryGet_RejectsExpiredAccessTokenInExistingCacheEntry()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryApiTokenSessionStore(cache);
        var now = DateTimeOffset.UtcNow;
        cache.Set("repair-api-session:old", new ApiTokenSession("token", now.AddMinutes(-1), now.AddHours(8)));
        Assert.IsFalse(store.TryGet("old", out _));
    }

    [TestMethod]
    public void Save_ValidSessionRemainsAvailableUntilRemoved()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new MemoryApiTokenSessionStore(cache);
        var now = DateTimeOffset.UtcNow;
        store.Save("session", new("token", now.AddMinutes(30), now.AddHours(8)));
        Assert.IsTrue(store.TryGet("session", out var result));
        Assert.AreEqual("token", result!.AccessToken);
        store.Remove("session");
        Assert.IsFalse(store.TryGet("session", out _));
    }
}
