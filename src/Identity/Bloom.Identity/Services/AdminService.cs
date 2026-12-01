using System.Buffers.Text;
using System.Text;
using Bloom.Identity.Audit;
using Bloom.Identity.Caching;
using Bloom.Identity.Contracts;
using Bloom.Identity.Context;
using Bloom.Identity.Crypto;
using Bloom.Identity.Data;
using Bloom.Identity.Errors;
using Bloom.Identity.Sessions;
using Bloom.Identity.Validation;
using Bloom.Identity.V1;
using Bloom.Shared.Caching;
using Bloom.Shared.Messaging;
using Bloom.Shared.Persistence;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Account = Bloom.Identity.Data.Account;

namespace Bloom.Identity.Services;

internal sealed record StaffRow(Guid Id, string EmailNormalized, string? Name, string? Role, string Status, bool MfaEnrolled, DateTimeOffset CreatedAt, DateTimeOffset? LastSignInAt);

internal sealed record AuditRow(Guid Id, DateTimeOffset OccurredAt, Guid ActorId, string ActorRole, string Service, string Action, string TargetType, string TargetId, string Details);

/// <summary>LLD 06-identity §3 component <c>Admin</c>; every method needs an admin (staff, role admin).</summary>
public sealed class AdminService(
    IdentityDbContext db, AuditWriter audit, OutboxWriter outbox, SessionService sessions, IdentityOptions options,
    ILogger<AdminService> logger, ReadCache reads) : Admin.AdminBase
{
    private static readonly TimeSpan InvitationLifetime = TimeSpan.FromHours(72);
    private const int DefaultPageSize = 50, MaxPageSize = 200;

    public override async Task<Empty> InviteStaff(InviteStaffRequest request, ServerCallContext context)
    {
        var caller = TrustedCaller.From(context).RequireAdmin();
        var (email, _) = Inputs.Email(request.Email);
        if (!StaffRoles.All.Contains(request.Role)) throw IdentityErrors.Validation("role", "Choose one of the staff roles.");
        if (await db.Accounts.AnyAsync(a => a.EmailNormalized == email, context.CancellationToken))
            throw IdentityErrors.Error(IdentityErrors.EmailTaken, "This email already has an account.");

        var now = await db.Database.NowAsync(context.CancellationToken);
        AddInvitation(email, request.Role, caller.UserId, now);
        audit.Add(caller, "identity.staff-invited", email, new { role = request.Role }, now); // no account yet: the target is the email (plan I26)
        await db.SaveChangesAsync(context.CancellationToken);
        reads.Delete(CacheKeys.Audit);
        return new Empty();
    }

    public override async Task<ListStaffResponse> ListStaff(Empty request, ServerCallContext context)
    {
        TrustedCaller.From(context).RequireAdmin();

        async Task<ListStaffResponse> Load()
        {
            var staff = await db.Accounts.AsNoTracking().Where(a => a.Type == AccountTypes.Staff).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
                .Select(a => new StaffRow(a.Id, a.EmailNormalized, a.Name, a.Role, a.Status, a.TotpSecretEnc != null, a.CreatedAt, a.LastSignInAt)).ToListAsync(context.CancellationToken);
            return new ListStaffResponse
            {
                Staff =
                {
                    staff.Select(a => new StaffMember
                    {
                        AccountId = a.Id.ToString(),
                        Email = a.EmailNormalized,
                        Name = a.Name ?? "",
                        Role = a.Role ?? "",
                        Status = a.Status,
                        MfaEnrolled = a.MfaEnrolled,
                        CreatedAt = Timestamp.FromDateTimeOffset(a.CreatedAt),
                        LastSignInAt = a.LastSignInAt is { } last ? Timestamp.FromDateTimeOffset(last) : null,
                    }),
                },
            };
        }

        return await reads.GetOrLoadAsync("list_staff", CacheKeys.Staff, ListStaffResponse.Parser, ReadCache.Shared, Load);
    }

    public override async Task<Empty> ChangeStaffRole(ChangeStaffRoleRequest request, ServerCallContext context)
    {
        var caller = TrustedCaller.From(context).RequireAdmin();
        if (!StaffRoles.All.Contains(request.Role)) throw IdentityErrors.Validation("role", "Choose one of the staff roles.");
        var ct = context.CancellationToken;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var target = await LockStaffAsync(request.Id, guardLastAdmin: request.Role != StaffRoles.Admin, "change the role of", ct);
        if (target.Role == request.Role) return new Empty();

        reads.DeleteAfterCommit(db, CacheKeys.Me(target.Id), CacheKeys.Staff, CacheKeys.Audit);
        var before = target.Role;
        target.Role = request.Role;
        await sessions.RevokeAllAsync(target, "staff_role_changed"); // new tokens must carry the new role
        audit.Add(caller, "identity.staff-role-changed", target.Id.ToString(), new { before, after = request.Role }, await db.Database.NowAsync(ct));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new Empty();
    }

    public override async Task<Empty> DeactivateStaff(StaffMemberRequest request, ServerCallContext context)
    {
        var caller = TrustedCaller.From(context).RequireAdmin();
        var ct = context.CancellationToken;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var target = await LockStaffAsync(request.Id, guardLastAdmin: true, "deactivate", ct);
        if (target.Status == AccountStatuses.Deactivated) return new Empty();

        reads.DeleteAfterCommit(db, CacheKeys.Staff, CacheKeys.Audit);
        target.Status = AccountStatuses.Deactivated;
        await sessions.RevokeAllAsync(target, "staff_deactivated");
        audit.Add(caller, "identity.staff-deactivated", target.Id.ToString(), new { before = AccountStatuses.Active, after = AccountStatuses.Deactivated }, await db.Database.NowAsync(ct));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new Empty();
    }

    public override async Task<Empty> ReactivateStaff(StaffMemberRequest request, ServerCallContext context)
    {
        var caller = TrustedCaller.From(context).RequireAdmin();
        var ct = context.CancellationToken;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var target = await LockStaffAsync(request.Id, guardLastAdmin: false, "reactivate", ct);
        if (target.Status == AccountStatuses.Active) return new Empty();

        reads.DeleteAfterCommit(db, CacheKeys.Staff, CacheKeys.Audit);
        target.Status = AccountStatuses.Active;
        audit.Add(caller, "identity.staff-reactivated", target.Id.ToString(), new { before = AccountStatuses.Deactivated, after = AccountStatuses.Active }, await db.Database.NowAsync(ct));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new Empty();
    }

    public override async Task<Empty> ResetStaffMfa(StaffMemberRequest request, ServerCallContext context)
    {
        var caller = TrustedCaller.From(context).RequireAdmin();
        var ct = context.CancellationToken;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var target = await LockStaffAsync(request.Id, guardLastAdmin: false, "reset the MFA of", ct);
        reads.DeleteAfterCommit(db, CacheKeys.Staff, CacheKeys.Audit);

        target.TotpSecretEnc = null;
        await sessions.RevokeAllAsync(target, "staff_mfa_reset");
        var now = await db.Database.NowAsync(ct);
        AddInvitation(target.EmailNormalized, target.Role!, caller.UserId, now);
        audit.Add(caller, "identity.staff-mfa-reset", target.Id.ToString(), new { }, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new Empty();
    }

    /// <summary>§5.1 / plan I22: ANDed filters, newest first by (occurred_at, id), keyset paging; the token is the last row's key.</summary>
    public override async Task<QueryAuditLogResponse> QueryAuditLog(QueryAuditLogRequest request, ServerCallContext context)
    {
        TrustedCaller.From(context).RequireAdmin();
        if (request.PageSize is < 0 or > MaxPageSize) throw IdentityErrors.Validation("page_size", $"Use a page size from 1 to {MaxPageSize}.");
        var size = request.PageSize == 0 ? DefaultPageSize : request.PageSize;

        async Task<QueryAuditLogResponse> Load()
        {
            var rows = db.AuditEntries.AsNoTracking();
            if (request.From is { } from) { var at = from.ToDateTimeOffset(); rows = rows.Where(a => a.OccurredAt >= at); }
            if (request.To is { } to) { var at = to.ToDateTimeOffset(); rows = rows.Where(a => a.OccurredAt < at); }
            if (request.ActorId != "")
            {
                if (!Guid.TryParse(request.ActorId, out var actor)) return new QueryAuditLogResponse(); // no row has a non-UUID actor
                rows = rows.Where(a => a.ActorId == actor);
            }
            if (request.Service != "") rows = rows.Where(a => a.Service == request.Service);
            if (request.Action != "") rows = rows.Where(a => a.Action == request.Action);
            if (request.TargetType != "") rows = rows.Where(a => a.TargetType == request.TargetType);
            if (request.TargetId != "") rows = rows.Where(a => a.TargetId == request.TargetId);
            if (request.PageToken != "")
            {
                var (at, id) = ReadPageToken(request.PageToken);
                rows = rows.Where(a => a.OccurredAt < at || (a.OccurredAt == at && a.Id.CompareTo(id) < 0));
            }

            var page = await rows.OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id).Take(size + 1)
                .Select(a => new AuditRow(a.Id, a.OccurredAt, a.ActorId, a.ActorRole, a.Service, a.Action, a.TargetType, a.TargetId, a.Details)).ToListAsync(context.CancellationToken);
            var response = new QueryAuditLogResponse
            {
                Entries =
                {
                    page.Take(size).Select(a => new AuditLogEntry
                    {
                        Id = a.Id.ToString(),
                        OccurredAt = Timestamp.FromDateTimeOffset(a.OccurredAt),
                        ActorId = a.ActorId.ToString(),
                        ActorRole = a.ActorRole,
                        Service = a.Service,
                        Action = a.Action,
                        TargetType = a.TargetType,
                        TargetId = a.TargetId,
                        DetailsJson = a.Details,
                    }),
                },
            };
            if (page.Count > size) response.NextPageToken = WritePageToken(page[size - 1]);
            return response;
        }

        return await reads.GetOrLoadFieldAsync("query_audit_log", CacheKeys.Audit, ReadCache.Field(request), QueryAuditLogResponse.Parser, ReadCache.Shared, Load);
    }

    private static string WritePageToken(AuditRow last) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{last.OccurredAt.UtcTicks}|{last.Id}"));

    private static (DateTimeOffset At, Guid Id) ReadPageToken(string token)
    {
        try
        {
            var parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token)).Split('|');
            if (parts.Length == 2 && long.TryParse(parts[0], out var ticks) && ticks >= 0 && ticks <= DateTime.MaxValue.Ticks && Guid.TryParse(parts[1], out var id))
                return (new DateTimeOffset(ticks, TimeSpan.Zero), id);
        }
        catch (FormatException) { }
        throw IdentityErrors.Validation("page_token", "The page token is not valid.");
    }

    /// <summary>
    /// Inside the caller's transaction: locks the target staff row and, when <paramref name="guardLastAdmin"/>, every active admin row first
    /// (in id order, so two admins acting on each other cannot deadlock) and refuses to take the only one away (§5.3, plan I25).
    /// </summary>
    /// <exception cref="Grpc.Core.RpcException"><c>NOT_FOUND</c> unless the id is a staff account; <c>LAST_ADMIN</c>.</exception>
    private async Task<Account> LockStaffAsync(string rawId, bool guardLastAdmin, string attempt, CancellationToken ct)
    {
        var notFound = IdentityErrors.Error(IdentityErrors.NotFound, "No such staff member.");
        if (!Guid.TryParse(rawId, out var id)) throw notFound;
        var admins = guardLastAdmin
            ? await db.Accounts.FromSql($"SELECT * FROM accounts WHERE type = 'staff' AND role = 'admin' AND status = 'active' ORDER BY id FOR UPDATE").ToListAsync(ct)
            : [];
        var target = (await db.Accounts.FromSql($"SELECT * FROM accounts WHERE id = {id} AND type = 'staff' FOR UPDATE").ToListAsync(ct)).SingleOrDefault()
            ?? throw notFound;
        if (admins.Count == 1 && admins[0].Id == id)
        {
            logger.LogWarning("LAST_ADMIN: refused to {Attempt} the only active admin {AccountId}", attempt, id);
            throw IdentityErrors.Error(IdentityErrors.LastAdmin, "This is the only active admin.");
        }
        return target;
    }

    /// <summary>Adds a 72 h invitation and its <c>staff-invited</c> message; the caller saves. The raw token leaves only inside the message's URL.</summary>
    private void AddInvitation(string emailNormalized, string role, Guid invitedBy, DateTimeOffset now)
    {
        var token = Opaque.NewToken();
        db.StaffInvitations.Add(new StaffInvitation
        {
            Id = Guid.CreateVersion7(),
            EmailNormalized = emailNormalized,
            Role = role,
            TokenHash = Opaque.Sha256(token),
            InvitedBy = invitedBy,
            ExpiresAt = now + InvitationLifetime,
        });
        outbox.PublishEvent(IdentityMessages.StaffInvited, new StaffInvitedV1(emailNormalized, role, $"{options.InviteBaseUrl}?token={token}"));
    }
}
