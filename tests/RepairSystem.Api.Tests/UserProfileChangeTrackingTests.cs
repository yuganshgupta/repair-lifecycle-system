using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;
using RepairSystem.Infrastructure.Data;
using RepairSystem.Infrastructure.Repositories.Users;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class UserProfileChangeTrackingTests
{
    [TestMethod]
    public async Task SaveProfileChanges_TracksOnlyChangedNameAndAddsAudit()
    {
        var interceptor = new CaptureSaveInterceptor();
        await using var context = CreateContext(interceptor);
        var user = AttachUser(context);
        user.FullName = "Updated User";

        await new UserRepository(context).SaveProfileChangesAsync(user, 99, "Editing Admin");

        Assert.AreEqual(1, interceptor.SaveCalls);
        CollectionAssert.AreEqual(new[] { nameof(User.FullName) }, interceptor.ModifiedProperties);
        var activity = interceptor.Activity!;
        Assert.AreEqual(BusinessActivityType.UserDetailsUpdated, activity.EventType);
        Assert.AreEqual(99, activity.ActorUserId);
        Assert.AreEqual(42, activity.TargetUserId);
        Assert.AreEqual("Editing Admin", activity.ActorName);
        Assert.AreEqual("Updated User", activity.TargetUserName);
        using var details = JsonDocument.Parse(activity.DetailsJson!);
        Assert.AreEqual(1, details.RootElement.GetArrayLength());
        AssertChange(details.RootElement[0], "FullName", "Original User", "Updated User");
        Assert.DoesNotContain("PasswordHash", activity.DetailsJson!);
        Assert.DoesNotContain("test-secret-hash", activity.DetailsJson!);
    }

    [TestMethod]
    public async Task SaveProfileChanges_RecordsEmailAndRoleChangesWithoutUnchangedName()
    {
        var interceptor = new CaptureSaveInterceptor();
        await using var context = CreateContext(interceptor);
        var user = AttachUser(context);
        user.Email = "updated@example.com";
        user.Role = UserRole.Technician;

        await new UserRepository(context).SaveProfileChangesAsync(user, 99, "Editing Admin");

        Assert.AreEqual(1, interceptor.SaveCalls);
        CollectionAssert.AreEquivalent(new[] { nameof(User.Email), nameof(User.Role) }, interceptor.ModifiedProperties);
        using var details = JsonDocument.Parse(interceptor.Activity!.DetailsJson!);
        Assert.AreEqual(2, details.RootElement.GetArrayLength());
        AssertChange(details.RootElement[0], "Email", "original@example.com", "updated@example.com");
        AssertChange(details.RootElement[1], "Role", "Customer", "Technician");
    }

    [TestMethod]
    public async Task SaveProfileChanges_SkipsSaveAndAuditForNoOpEdit()
    {
        var interceptor = new CaptureSaveInterceptor();
        await using var context = CreateContext(interceptor);
        var user = AttachUser(context);
        user.FullName = "Original User";
        user.Email = "original@example.com";
        user.Role = UserRole.Customer;

        await new UserRepository(context).SaveProfileChangesAsync(user, 99, "Editing Admin");

        Assert.AreEqual(0, interceptor.SaveCalls);
        Assert.AreEqual(EntityState.Unchanged, context.Entry(user).State);
        Assert.AreEqual(0, context.ChangeTracker.Entries<BusinessActivityEvent>().Count());
    }

    private static RepairDbContext CreateContext(CaptureSaveInterceptor interceptor) => new(
        new DbContextOptionsBuilder<RepairDbContext>()
            .UseSqlServer("Server=localhost;Database=UnusedProfileTrackingTest;Integrated Security=True;TrustServerCertificate=True")
            .AddInterceptors(interceptor)
            .Options);

    private static User AttachUser(RepairDbContext context)
    {
        var user = new User
        {
            UserId = 42,
            FullName = "Original User",
            Email = "original@example.com",
            Role = UserRole.Customer,
            PasswordHash = "test-secret-hash"
        };
        context.Users.Attach(user);
        return user;
    }

    private static void AssertChange(JsonElement change, string property, string previous, string current)
    {
        Assert.AreEqual(property, change.GetProperty("Property").GetString());
        Assert.AreEqual(previous, change.GetProperty("PreviousValue").GetString());
        Assert.AreEqual(current, change.GetProperty("NewValue").GetString());
    }

    // Exercise real EF Core tracking with the SQL Server provider, without
    // contacting a database. This is not a database integration test.
    private sealed class CaptureSaveInterceptor : SaveChangesInterceptor
    {
        public int SaveCalls { get; private set; }
        public string[] ModifiedProperties { get; private set; } = [];
        public BusinessActivityEvent? Activity { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            SaveCalls++;
            var tracker = eventData.Context!.ChangeTracker;
            var user = tracker.Entries<User>().Single();
            ModifiedProperties = user.Properties.Where(p => p.IsModified)
                .Select(p => p.Metadata.Name).ToArray();
            Activity = tracker.Entries<BusinessActivityEvent>()
                .Single(e => e.State == EntityState.Added).Entity;
            return ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(2));
        }
    }
}
