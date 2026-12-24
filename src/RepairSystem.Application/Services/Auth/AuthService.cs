using Microsoft.AspNetCore.Identity;
using RepairSystem.Application.Contracts.Auth;
using RepairSystem.Application.Contracts.Users;
using RepairSystem.Application.Interfaces.Auth;
using RepairSystem.Application.Interfaces.Users;
using RepairSystem.Domain.Entities;
using RepairSystem.Domain.Enums;

namespace RepairSystem.Application.Services.Auth;

public class AuthService : IAuthService
{
    private readonly IUserRepository _userRepository;
    private readonly IPasswordHasher<User> _passwordHasher;

    public AuthService(IUserRepository userRepository , IPasswordHasher<User> passwordHasher)
    {
        _userRepository = userRepository;
        _passwordHasher = passwordHasher;
    }

    public async Task<bool> RegisterAsync(RegisterRequestDto request)
    {
        var email = request.Email.Trim().ToLowerInvariant();

        // Check if someone has already registered with this email
        if (await _userRepository.EmailExistsAsync(email))
        {
            return false;
        }

        var user = new User
        {
            FullName = request.FullName.Trim(),
            Email = email,
            PhoneNumber = string.IsNullOrWhiteSpace(request.PhoneNumber)
        ? null
        : request.PhoneNumber.Trim(),
            Role = UserRole.Customer
        };

        user.PasswordHash = _passwordHasher.HashPassword(user, request.Password);
        await _userRepository.AddAsync(user);

        return true;

    }


    public async Task<LoginResultDto?> LoginAsync(LoginRequestDto request)
    {
        // Find the user using the email they entered
        var email = request.Email.Trim().ToLowerInvariant();
        var user = await _userRepository.FindByEmailAsync(email);

        // Don't allow login if the account doesn't exist or is inactive
        if (user is null || !user.IsActive)
        {
            return null;
        }

        // Check the password against the stored hash
        var passwordResult = _passwordHasher.VerifyHashedPassword(
            user,
            user.PasswordHash,
            request.Password);

        if (passwordResult == PasswordVerificationResult.Failed)
        {
            return null;
        }

        // Return only the information needed to create the login token
        return new LoginResultDto
        {
            UserId = user.UserId,
            FullName = user.FullName,
            Email = user.Email,
            Role = user.Role
        };
    }

    public async Task<bool> CreateUserAsync(
    CreateUserRequestDto request)
    {
        var role = request.Role switch
        {
            nameof(UserRole.Customer) => UserRole.Customer,
            nameof(UserRole.Technician) => UserRole.Technician,
            nameof(UserRole.Admin) => UserRole.Admin,
            _ => (UserRole?)null
        };

        if (role is null)
        {
            return false;
        }

        var email = request.Email.Trim().ToLowerInvariant();

        if (await _userRepository.EmailExistsAsync(email))
        {
            return false;
        }

        var user = new User
        {
            FullName = request.FullName.Trim(),
            Email = email,
            Role = role.Value,
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        user.PasswordHash = _passwordHasher.HashPassword(
            user,
            request.Password);

        await _userRepository.AddAsync(user);

        return true;
    }

    public async Task<IReadOnlyList<AdminUserDto>> GetUsersAsync()
    {
        var users = await _userRepository.GetAllAsync();

        return users.Select(user => new AdminUserDto
        {
            UserId = user.UserId,
            FullName = user.FullName,
            Email = user.Email,
            Role = user.Role.ToString(),
            IsActive = user.IsActive,
            CreatedAt = user.CreatedAt
        }).ToList();
    }

    public Task<UserUpdateResult> UpdateUserAsync(
        int requestingAdminId, int userId, UpdateUserRequestDto request) =>
        _userRepository.ExecuteAccountChangeAsync(() =>
            UpdateUserCoreAsync(requestingAdminId, userId, request));

    private async Task<UserUpdateResult> UpdateUserCoreAsync(
        int requestingAdminId, int userId, UpdateUserRequestDto request)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestingAdminId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(userId);
        ArgumentNullException.ThrowIfNull(request);

        var role = request.Role switch
        {
            nameof(UserRole.Customer) => UserRole.Customer,
            nameof(UserRole.Technician) => UserRole.Technician,
            nameof(UserRole.Admin) => UserRole.Admin,
            _ => (UserRole?)null
        };

        if (role is null)
        {
            return UserUpdateResult.InvalidRole;
        }

        // Check the actor again within the account-change transaction and
        // snapshot the name before editing (the Admin may be editing themselves).
        var actor = await _userRepository.GetByIdAsync(requestingAdminId);
        if (actor is null || !actor.IsActive || actor.Role != UserRole.Admin)
            return UserUpdateResult.Forbidden;

        var actorName = actor.FullName;
        var user = await _userRepository.GetByIdAsync(userId);

        if (user is null)
        {
            return UserUpdateResult.NotFound;
        }

        var email = request.Email.Trim().ToLowerInvariant();

        var existingUser =
            await _userRepository.FindByEmailAsync(email);

        if (existingUser is not null &&
            existingUser.UserId != userId)
        {
            return UserUpdateResult.EmailAlreadyExists;
        }

        if (user.Role != role.Value)
        {
            if (user.Role == UserRole.Customer || role.Value == UserRole.Customer)
            {
                return UserUpdateResult.RoleTransitionNotAllowed;
            }

            if (user.IsActive && user.Role == UserRole.Admin &&
                await _userRepository.CountActiveAdminsAsync() <= 1)
            {
                return UserUpdateResult.CannotDemoteLastActiveAdmin;
            }

            if (await _userRepository.HasOpenComplaintsAsync(userId, user.Role))
            {
                return UserUpdateResult.HasOpenComplaints;
            }
        }

        user.FullName = request.FullName.Trim();
        user.Email = email;
        user.Role = role.Value;

        await _userRepository.SaveProfileChangesAsync(user, requestingAdminId, actorName);

        return UserUpdateResult.Updated;
    }

    public Task<UserStatusUpdateResult> UpdateUserStatusAsync(
        int requestingAdminId, int targetUserId, bool isActive) =>
        _userRepository.ExecuteAccountChangeAsync(() =>
            UpdateUserStatusCoreAsync(requestingAdminId, targetUserId, isActive));

    private async Task<UserStatusUpdateResult> UpdateUserStatusCoreAsync(
        int requestingAdminId, int targetUserId, bool isActive)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestingAdminId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetUserId);

        // JWT validation happens before the operation. Recheck the actor under
        // the same serializable transaction that protects the account change.
        var actor = await _userRepository.GetByIdAsync(requestingAdminId);
        if (actor is null || !actor.IsActive || actor.Role != UserRole.Admin)
            return UserStatusUpdateResult.Forbidden;

        var targetUser = await _userRepository.GetByIdAsync(targetUserId);

        if (targetUser is null)
            return UserStatusUpdateResult.NotFound;

        if (targetUser.IsActive == isActive)
            return UserStatusUpdateResult.AlreadyInRequestedState;

        if (!isActive)
        {
            if (requestingAdminId == targetUserId)
                return UserStatusUpdateResult.CannotDeactivateOwnAccount;

            if (targetUser.Role == UserRole.Admin)
            {
                var activeAdminCount =
                    await _userRepository.CountActiveAdminsAsync();

                if (activeAdminCount <= 1)
                    return UserStatusUpdateResult.CannotDeactivateLastActiveAdmin;
            }

            if (await _userRepository.HasOpenComplaintsAsync(targetUserId, targetUser.Role))
                return UserStatusUpdateResult.HasOpenComplaints;
        }

        targetUser.IsActive = isActive;

        var eventType = isActive ? BusinessActivityType.UserActivated : BusinessActivityType.UserDeactivated;
        var activity = BusinessActivityEvent.Create(eventType, actor.FullName, actor.Role.ToString(),
            isActive ? "User activated" : "User deactivated",
            $"Administrator changed account #{targetUserId} active status to {isActive}.",
            actorUserId: requestingAdminId, targetUserId: targetUserId, targetUserName: targetUser.FullName);

        await _userRepository.UpdateAsync(targetUser, activity);

        return UserStatusUpdateResult.Updated;
    }

}
