using MatBu.Data;
using MatBu.Models;

namespace MatBu.Logic;

/// <summary>A user in the list, with whether a session of it is open.</summary>
public sealed record UserRow(AppUser User, bool HasActiveSession);

/// <summary>The local users and their roles. Only administrators read or change them.</summary>
public static class UserLogic
{
    public static IReadOnlyList<UserRow> List(Biz biz, string? search = null, UserRole? role = null, string? sort = null)
    {
        biz.RequireAdmin();
        var data = biz.Store.Read();
        var now = DateTimeOffset.UtcNow;
        var signedIn = data.UserSessions.Where(session => session.ExpiresDate > now).Select(session => session.UserId).ToHashSet();
        var users = data.Users.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            users = users.Where(user => user.UserName.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (role is not null)
        {
            users = users.Where(user => user.Role == role);
        }

        users = sort == "updated"
            ? users.OrderByDescending(user => user.UpdateDate)
            : users.OrderBy(user => user.UserName, StringComparer.OrdinalIgnoreCase);
        return users.Select(user => new UserRow(user, signedIn.Contains(user.Id))).ToList();
    }

    public static AppUser? Get(Biz biz, long id)
    {
        biz.RequireAdmin();
        return biz.Store.Read().Users.FirstOrDefault(user => user.Id == id);
    }

    /// <summary>Creates (<paramref name="id"/> null) or changes a user; an empty password keeps the current one. Answers the id.</summary>
    public static long Save(Biz biz, long? id, string? userName, UserRole role, string? password)
    {
        biz.RequireAdmin();
        var name = (userName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw new BizException("Ein Benutzername ist erforderlich.", "UserName");
        }

        if (!Enum.IsDefined(role))
        {
            throw new BizException("Die Rolle ist ungültig.", "Role");
        }

        var data = biz.Store.Read();
        var existing = id is null ? null : data.Users.FirstOrDefault(user => user.Id == id) ?? throw new BizException("Den Benutzer gibt es nicht mehr.");
        if (data.Users.Any(user => user.Id != id && user.UserName.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BizException("Der Benutzername ist bereits vergeben.", "UserName");
        }

        if (existing is null && string.IsNullOrWhiteSpace(password))
        {
            throw new BizException("Für neue Benutzer ist ein Passwort erforderlich.", "Password");
        }

        if (existing?.Role == UserRole.Admin && role != UserRole.Admin && data.Users.Count(user => user.Role == UserRole.Admin) == 1)
        {
            throw new BizException("Der letzte Administrator kann seine Rolle nicht abgeben.", "Role");
        }

        var savedId = id ?? 0;
        biz.Store.Update(current =>
        {
            var user = existing is null ? null : current.Users.First(item => item.Id == existing.Id);
            if (user is null)
            {
                user = new AppUser { Id = biz.Store.NextId(current.Users.Select(item => item.Id)) };
                biz.Stamp(user, created: true);
                current.Users.Add(user);
            }
            else
            {
                biz.Stamp(user, created: false);
            }

            user.UserName = name;
            user.Role = role;
            if (!string.IsNullOrWhiteSpace(password))
            {
                user.PasswordHash = PersistentStore.HashPassword(password);
            }

            savedId = user.Id;
        });
        return savedId;
    }

    /// <summary>Deletes a user and its sessions. The last administrator and the signed-in user themselves stay.</summary>
    public static void Delete(Biz biz, long id)
    {
        biz.RequireAdmin();
        var data = biz.Store.Read();
        var user = data.Users.FirstOrDefault(item => item.Id == id);
        if (user is null)
        {
            return;
        }

        if (user.Id == biz.UserId)
        {
            throw new BizException("Du kannst dich nicht selbst löschen.");
        }

        if (user.Role == UserRole.Admin && data.Users.Count(item => item.Role == UserRole.Admin) == 1)
        {
            throw new BizException("Der letzte Administrator kann nicht gelöscht werden.");
        }

        if (data.DesktopDevices.Any(item => item.UserId == id))
        {
            throw new BizException("Diese Person hat noch Computer mit Sicherungen. Bitte zuerst die Computer löschen.");
        }

        biz.Store.Update(current =>
        {
            current.Users.RemoveAll(item => item.Id == id);
            current.DesktopProfiles.RemoveAll(item => item.UserId == id);
            current.UserSessions.RemoveAll(session => session.UserId == id);
        });
    }

    public static string RoleLabel(UserRole role) => role switch
    {
        UserRole.Admin => "Administrator",
        UserRole.Operator => "Operator",
        UserRole.User => "Benutzer",
        _ => role.ToString(),
    };
}
