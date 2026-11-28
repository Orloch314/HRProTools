using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HRProTools.Web.Data;
using HRProTools.Web.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HRProTools.Web.Services;

public sealed record EmployeeEmailResult(bool EmailSent, string Message);
public sealed record PendingAccountEmail(string Email, string TokenHash, DateTimeOffset RequestedAtUtc, string Delivery);
public sealed record InvitationDelivery(DateTimeOffset PreparedAtUtc, string Status);
public sealed class EmployeeEmailForm
{
    [Required(ErrorMessage = "Ingrese el nuevo correo."), EmailAddress(ErrorMessage = "Ingrese un correo válido."), MaxLength(254)]
    public string Email { get; set; } = "";
}

// All Identity/contact changes share the same PostgreSQL transaction. SMTP happens after commit.
// Pending state reuses Identity's existing user-token store; no duplicate accounts/tables are needed.
public sealed class EmployeeIdentityEmailService(ApplicationDbContext db, UserManager<ApplicationUser> users,
    INotificationEmailTransport mail, TenantDbContextFactory factory, NavigationManager navigation, IConfiguration configuration)
{
    public const string Provider = "HRProTools.EmployeeAccess";
    public const string PendingName = "PendingEmail";
    public const string InvitationName = "InvitationDelivery";
    private const string InvalidLink = "El enlace no es válido, venció o ya fue utilizado. Solicite uno nuevo.";

    public static string NormalizeAddress(string value, bool optional = false)
    {
        var email = value.Trim().ToLowerInvariant();
        if (optional && email.Length == 0) return email;
        if (email.Length > 254 || !new EmailAddressAttribute().IsValid(email))
            throw new InvalidOperationException("Ingrese un correo electrónico válido de hasta 254 caracteres.");
        return email;
    }

    public async Task<PendingAccountEmail?> PendingAsync(ApplicationUser user) =>
        Parse<PendingAccountEmail>(await users.GetAuthenticationTokenAsync(user, Provider, PendingName));

    public async Task<DateTimeOffset?> InvitationAcceptedBySmtpAtAsync(ApplicationUser user) =>
        Parse<InvitationDelivery>(await users.GetAuthenticationTokenAsync(user, Provider, InvitationName))?.Status == "Accepted" ? user.InvitationSentAtUtc : null;

    public async Task<string> DeliveryAsync(ApplicationUser user)
    {
        if (Established(user)) return "Completada";
        var delivery = Parse<InvitationDelivery>(await users.GetAuthenticationTokenAsync(user, Provider, InvitationName));
        return delivery?.Status switch
        {
            "Accepted" => "Aceptada por SMTP", "Failed" => "Envío no confirmado; puede reenviar",
            "Corrected" => "Correo corregido; reenvío pendiente", "Prepared" => "Preparada; no enviada",
            _ => "Preparada; envío anterior no verificado"
        };
    }

    public async Task<EmployeeEmailResult> UpdatePersonAsync(Tenant tenant, Guid employmentId, string actor,
        string givenNames, string familyNames, string email, string phone, CancellationToken ct = default)
    {
        await AuthorizeAdministratorAsync(tenant, actor, ct);
        await using var lookup = factory.Create(tenant.SchemaName);
        var personId = await lookup.Employments.Where(x => x.Id == employmentId).Select(x => (Guid?)x.PersonId).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("El funcionario no pertenece a este grupo.");
        await using var gate = await AccountEmailGate.EnterAsync(db, tenant.Id, personId, null, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAddressesAsync(ct);
        await using var local = await SharedTenantAsync(tenant.SchemaName, ct);
        var employment = await local.Employments.Include(x => x.Person).SingleAsync(x => x.Id == employmentId && x.PersonId == personId, ct);
        var person = employment.Person;
        var user = await users.Users.SingleOrDefaultAsync(x => x.TenantId == tenant.Id && x.PersonId == personId, ct);
        email = NormalizeAddress(email, user is null);
        if (givenNames.Trim().Length is 0 or > 160 || familyNames.Trim().Length is 0 or > 160 || phone.Trim().Length > 40)
            throw new InvalidOperationException("Revise nombres, apellidos y celular.");
        await AvailableAsync(email, user?.Id, ct);
        var old = person.Email;
        person.GivenNames = givenNames.Trim(); person.FamilyNames = familyNames.Trim(); person.Phone = phone.Trim();
        person.UpdatedAtUtc = employment.UpdatedAtUtc = DateTimeOffset.UtcNow;
        string? token = null;
        var activeChange = user is not null && Established(user) && users.NormalizeEmail(user.Email!) != users.NormalizeEmail(email);
        if (activeChange)
        {
            token = await PrepareChangeAsync(user!, email, actor, ct);
            // Keep the verified/contact address until possession of the new address is proven.
        }
        else
        {
            person.Email = email;
            if (user is not null && !Established(user) && users.NormalizeEmail(user.Email!) != users.NormalizeEmail(email))
            {
                user.Email = user.UserName = email; user.EmailConfirmed = false; user.IsActive = false;
                user.InvitationSentAtUtc = null;
                Ensure(await users.UpdateAsync(user)); Ensure(await users.UpdateSecurityStampAsync(user));
                Ensure(await users.SetAuthenticationTokenAsync(user, Provider, InvitationName,
                    JsonSerializer.Serialize(new InvitationDelivery(DateTimeOffset.UtcNow, "Corrected"))));
            }
            if (user is not null && Established(user)) Ensure(await users.RemoveAuthenticationTokenAsync(user, Provider, PendingName));
        }
        Audit(tenant.Id, actor, "EmployeeEmailCorrected", user?.Id ?? personId.ToString(), new { PersonId = personId, Previous = old, Requested = email, PendingVerification = activeChange });
        await local.SaveChangesAsync(ct); await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        if (token is not null) return await SendVerificationAsync(user!, email, token, actor, ct);
        return new(false, user is not null && !Established(user)
            ? "Datos guardados. La invitación utilizará el correo mostrado; puede reenviarla desde Acceso al sistema."
            : "Datos actualizados.");
    }

    public async Task<EmployeeInvitationResult> InviteAsync(Tenant tenant, Guid employmentId, string actor, CancellationToken ct = default)
    {
        await AuthorizeAdministratorAsync(tenant, actor, ct);
        await using var lookup = factory.Create(tenant.SchemaName);
        var personId = await lookup.Employments.Where(x => x.Id == employmentId && x.Status == EmploymentStatuses.Active)
            .Select(x => (Guid?)x.PersonId).SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("El vínculo laboral no está activo en este grupo.");
        await using var gate = await AccountEmailGate.EnterAsync(db, tenant.Id, personId, null, ct);
        ApplicationUser user; string link; string email;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAddressesAsync(ct);
            await using var local = await SharedTenantAsync(tenant.SchemaName, ct);
            var employee = await local.Employments.Include(x => x.Person).SingleAsync(x => x.Id == employmentId, ct);
            email = NormalizeAddress(employee.Person.Email);
            user = (await users.Users.SingleOrDefaultAsync(x => x.TenantId == tenant.Id && x.PersonId == personId, ct))!;
            if (user is not null && Established(user)) throw new InvalidOperationException("La cuenta ya completó su acceso. Solicite un cambio de correo o reactive la cuenta; no necesita otra invitación.");
            await AvailableAsync(email, user?.Id, ct);
            if (user is null)
            {
                user = new ApplicationUser { UserName = email, Email = email, TenantId = tenant.Id, PersonId = personId, IsActive = false, EmailConfirmed = false };
                Ensure(await users.CreateAsync(user));
            }
            else
            {
                user.Email = user.UserName = email; user.EmailConfirmed = false; user.IsActive = false;
                Ensure(await users.UpdateAsync(user)); Ensure(await users.UpdateSecurityStampAsync(user));
            }
            user.ActiveEmploymentId = employmentId; user.DisplayName = employee.Person.GivenNames + " " + employee.Person.FamilyNames;
            user.InvitationSentAtUtc = null;
            Ensure(await users.UpdateAsync(user));
            if (!await users.IsInRoleAsync(user, AppRoles.Employee)) Ensure(await users.AddToRoleAsync(user, AppRoles.Employee));
            Ensure(await users.SetAuthenticationTokenAsync(user, Provider, InvitationName, JsonSerializer.Serialize(new InvitationDelivery(DateTimeOffset.UtcNow, "Prepared"))));
            link = Link("Account/AcceptInvitation", new() { ["email"] = email, ["code"] = Encode(await users.GeneratePasswordResetTokenAsync(user)) });
            Audit(tenant.Id, actor, "EmployeeInvitationPrepared", user.Id, new { Recipient = email });
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        }
        var sent = await TrySendAsync(email, $"Invitación para acceder a {tenant.Name} en HR ProTools",
            $"<h1>Bienvenido a HR ProTools</h1><p><a href=\"{WebUtility.HtmlEncode(link)}\">Completar invitación</a></p><p>Vence en 24 horas y reemplaza los enlaces anteriores.</p>", ct);
        user.InvitationSentAtUtc = sent ? DateTimeOffset.UtcNow : null;
        Ensure(await users.UpdateAsync(user));
        Ensure(await users.SetAuthenticationTokenAsync(user, Provider, InvitationName, JsonSerializer.Serialize(new InvitationDelivery(DateTimeOffset.UtcNow, sent ? "Accepted" : "Failed"))));
        Audit(tenant.Id, actor, sent ? "EmployeeInvitationSmtpAccepted" : "EmployeeInvitationSmtpUnconfirmed", user.Id, new { Recipient = email });
        await db.SaveChangesAsync(ct);
        return new(sent, link, sent ? $"Invitación aceptada por SMTP para {email}." : $"Cuenta preparada para {email}, pero el envío no está confirmado. Puede reintentar o utilizar el enlace manual.");
    }

    public async Task<EmployeeEmailResult> RequestAsync(Tenant tenant, Guid employmentId, string actor, string email, CancellationToken ct = default)
    {
        await AuthorizeAdministratorAsync(tenant, actor, ct);
        await using var local = factory.Create(tenant.SchemaName);
        var personId = await local.Employments.Where(x => x.Id == employmentId).Select(x => (Guid?)x.PersonId).SingleOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("El funcionario no pertenece a este grupo.");
        var user = await users.Users.SingleOrDefaultAsync(x => x.TenantId == tenant.Id && x.PersonId == personId, ct)
            ?? throw new InvalidOperationException("Guarde el correo de contacto antes de preparar la invitación.");
        return await RequestForUserAsync(user, actor, email, ct);
    }

    public async Task<EmployeeEmailResult> RequestSelfAsync(string userId, string email, CancellationToken ct = default)
    {
        var user = await users.FindByIdAsync(userId) ?? throw new UnauthorizedAccessException();
        if (!user.IsActive || !user.EmailConfirmed) throw new UnauthorizedAccessException();
        return await RequestForUserAsync(user, user.Id, email, ct);
    }

    private async Task<EmployeeEmailResult> RequestForUserAsync(ApplicationUser user, string actor, string email, CancellationToken ct)
    {
        if (!Established(user)) throw new InvalidOperationException("Corrija primero el correo de la invitación pendiente.");
        email = NormalizeAddress(email);
        await using var gate = await AccountEmailGate.EnterAsync(db, user.TenantId, user.PersonId, user.Id, ct);
        await db.Entry(user).ReloadAsync(ct);
        if (users.NormalizeEmail(user.Email!) == users.NormalizeEmail(email)) return new(false, "La dirección de acceso no ha cambiado.");
        string token;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAddressesAsync(ct); await AvailableAsync(email, user.Id, ct);
            token = await PrepareChangeAsync(user, email, actor, ct);
            await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        }
        return await SendVerificationAsync(user, email, token, actor, ct);
    }

    private async Task<string> PrepareChangeAsync(ApplicationUser user, string email, string actor, CancellationToken ct)
    {
        var token = await users.GenerateChangeEmailTokenAsync(user, email);
        Ensure(await users.SetAuthenticationTokenAsync(user, Provider, PendingName,
            JsonSerializer.Serialize(new PendingAccountEmail(email, Hash(token), DateTimeOffset.UtcNow, "Prepared"))));
        Audit(user.TenantId, actor, "EmployeeEmailChangeRequested", user.Id, new { Previous = user.Email, Requested = email });
        return token;
    }

    private async Task<EmployeeEmailResult> SendVerificationAsync(ApplicationUser user, string email, string token, string actor, CancellationToken ct)
    {
        var link = Link("Account/ConfirmEmailChange", new() { ["userId"] = user.Id, ["email"] = email, ["code"] = Encode(token) });
        var sent = await TrySendAsync(email, "Verifique su nuevo correo — HR ProTools",
            $"<p>Se solicitó cambiar el correo de acceso de su cuenta.</p><p><a href=\"{WebUtility.HtmlEncode(link)}\">Confirmar nueva dirección</a></p><p>Vence en 24 horas. Si no solicitó este cambio, no lo confirme.</p>", ct);
        var pending = await PendingAsync(user);
        if (pending is not null) Ensure(await users.SetAuthenticationTokenAsync(user, Provider, PendingName, JsonSerializer.Serialize(pending with { Delivery = sent ? "Accepted" : "Failed" })));
        Audit(user.TenantId, actor, sent ? "EmployeeEmailVerificationSmtpAccepted" : "EmployeeEmailVerificationSmtpUnconfirmed", user.Id, new { Recipient = email });
        await db.SaveChangesAsync(ct);
        return new(sent, sent ? $"Verificación enviada a {email}. El correo de acceso actual se conserva hasta confirmar."
            : $"Cambio pendiente guardado para {email}; el envío no está confirmado. Reintente la verificación. El acceso actual se conserva.");
    }

    public async Task<InvitationAcceptanceResult> ConfirmAsync(string? userId, string? email, string? encodedCode, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || userId.Length > 450 || string.IsNullOrWhiteSpace(email) || email.Length > 254 || string.IsNullOrWhiteSpace(encodedCode) || encodedCode.Length > 8192) return new(false, InvalidLink);
        var user = await users.FindByIdAsync(userId); if (user is null) return new(false, InvalidLink);
        await using var gate = await AccountEmailGate.EnterAsync(db, user.TenantId, user.PersonId, user.Id, ct);
        await db.Entry(user).ReloadAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAddressesAsync(ct);
        var pending = await PendingAsync(user);
        string token;
        try { token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(encodedCode)); }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { return new(false, InvalidLink); }
        if (pending is null || pending.Email != email || pending.RequestedAtUtc < DateTimeOffset.UtcNow.AddHours(-24) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(pending.TokenHash), Encoding.ASCII.GetBytes(Hash(token))) || !Established(user)) return new(false, InvalidLink);
        Tenant? tenant = null;
        if (user.TenantId is Guid tenantId)
        {
            tenant = await db.Tenants.SingleOrDefaultAsync(x => x.Id == tenantId && x.Status == TenantStatuses.Active, ct);
            if (tenant is null) return new(false, InvalidLink);
        }
        try { await AvailableAsync(email, user.Id, ct); }
        catch (InvalidOperationException) { return new(false, "El correo ya no está disponible. Solicite otro cambio."); }
        var old = user.Email!;
        var result = await users.ChangeEmailAsync(user, email, token);
        if (!result.Succeeded) return new(false, InvalidLink);
        Ensure(await users.SetUserNameAsync(user, email)); Ensure(await users.UpdateSecurityStampAsync(user));
        Ensure(await users.RemoveAuthenticationTokenAsync(user, Provider, PendingName));
        if (tenant is not null && user.PersonId is Guid personId)
        {
            await using var local = await SharedTenantAsync(tenant.SchemaName, ct);
            var person = await local.People.SingleOrDefaultAsync(x => x.Id == personId, ct);
            if (person is null) throw new InvalidOperationException("La persona vinculada no existe; el cambio no se confirmó.");
            person.Email = email; person.UpdatedAtUtc = DateTimeOffset.UtcNow; await local.SaveChangesAsync(ct);
        }
        Audit(user.TenantId, user.Id, "EmployeeEmailChanged", user.Id, new { Previous = old, Confirmed = email });
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        var notified = await TrySendAsync(old, "Cambio de correo confirmado — HR ProTools",
            "<p>Se confirmó el cambio del correo de acceso de su cuenta HR ProTools. Si no lo reconoce, contacte al administrador. Este aviso no contiene contraseñas ni enlaces de acceso.</p>", ct);
        Audit(user.TenantId, user.Id, notified ? "PreviousEmailNoticeSmtpAccepted" : "PreviousEmailNoticeSmtpUnconfirmed", user.Id, new { Recipient = old });
        await db.SaveChangesAsync(ct);
        return new(true, "Correo confirmado. Inicie sesión con la nueva dirección y su contraseña habitual. Las sesiones anteriores se invalidan en un máximo de 30 segundos.");
    }

    private async Task<bool> TrySendAsync(string recipient, string subject, string html, CancellationToken ct)
    {
        try { if (!await mail.IsConfiguredAsync(ct)) return false; await mail.SendAsync(recipient, subject, html, ct); return true; }
        catch (Exception) { return false; } // Persisted changes survive SMTP failures; never expose SMTP exceptions/tokens.
    }
    private async Task AvailableAsync(string email, string? ownId, CancellationToken ct)
    {
        if (email.Length == 0) return;
        var normalized = users.NormalizeEmail(email);
        if (await db.Users.AnyAsync(x => x.Id != ownId && (x.NormalizedEmail == normalized || x.NormalizedUserName == users.NormalizeName(email)), ct))
            throw new InvalidOperationException("El correo ya está vinculado a otra cuenta. No se reasignan cuentas automáticamente.");
        var other = await db.UserTokens.Where(x => x.LoginProvider == Provider && x.Name == PendingName && x.UserId != ownId).Select(x => x.Value).ToListAsync(ct);
        if (other.Select(Parse<PendingAccountEmail>).Any(x => x is not null && x.RequestedAtUtc >= DateTimeOffset.UtcNow.AddHours(-24) && users.NormalizeEmail(x.Email) == normalized))
            throw new InvalidOperationException("El correo ya está pendiente de confirmación en otra cuenta.");
    }
    private async Task AuthorizeAdministratorAsync(Tenant tenant, string actor, CancellationToken ct)
    {
        if (!TenantSchemaNames.IsValid(tenant.SchemaName) || !await db.Tenants.AnyAsync(x => x.Id == tenant.Id && x.SchemaName == tenant.SchemaName && x.Status == TenantStatuses.Active, ct)) throw new UnauthorizedAccessException();
        var admin = await users.FindByIdAsync(actor);
        if (admin is null || admin.TenantId != tenant.Id || !admin.IsActive || admin.MustChangePassword || !await users.IsInRoleAsync(admin, AppRoles.TenantAdministrator))
            throw new UnauthorizedAccessException("Solo el administrador tenant puede cambiar correos y gestionar invitaciones.");
    }
    private Task LockAddressesAsync(CancellationToken ct) => db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('HRProTools:identity-email-addresses'))", ct);
    private async Task<TenantDbContext> SharedTenantAsync(string schema, CancellationToken ct)
    {
        if (!TenantSchemaNames.IsValid(schema)) throw new UnauthorizedAccessException();
#pragma warning disable EF1003
        await db.Database.ExecuteSqlRawAsync("SET LOCAL search_path TO \"" + schema + "\"", ct);
#pragma warning restore EF1003
        var local = new TenantDbContext(new DbContextOptionsBuilder<TenantDbContext>().UseNpgsql(db.Database.GetDbConnection()).Options);
        await local.Database.UseTransactionAsync(db.Database.CurrentTransaction!.GetDbTransaction(), ct);
        return local;
    }
    private void Audit(Guid? tenantId, string actor, string action, string subject, object detail) =>
        db.OperationLogs.Add(new OperationLog { TenantId = tenantId, ActorUserId = actor, Action = action, Subject = subject, Detail = JsonSerializer.Serialize(detail) });
    private string Link(string path, Dictionary<string, string?> query)
    {
        var endpoint = Uri.TryCreate(configuration["Application:PublicBaseUrl"], UriKind.Absolute, out var root) && root.Scheme is "https" or "http"
            ? new Uri(new Uri(root.AbsoluteUri.TrimEnd('/') + "/"), path).AbsoluteUri : navigation.ToAbsoluteUri(path).AbsoluteUri;
        return QueryHelpers.AddQueryString(endpoint, query);
    }
    public static bool Established(ApplicationUser user) => (user.IsActive && user.EmailConfirmed) || user.InvitationAcceptedAtUtc is not null || user.PasswordHash is not null;
    private static T? Parse<T>(string? value) => value is null ? default : JsonSerializer.Deserialize<T>(value);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string Encode(string value) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(value));
    private static void Ensure(IdentityResult result) { if (!result.Succeeded) throw new InvalidOperationException(string.Join(" ", result.Errors.Select(x => x.Description))); }
}

internal sealed class AccountEmailGate(ApplicationDbContext db, string key) : IAsyncDisposable
{
    public static async Task<AccountEmailGate> EnterAsync(ApplicationDbContext db, Guid? tenantId, Guid? personId, string? userId, CancellationToken ct)
    {
        var key = personId is not null ? $"{tenantId}:{personId}" : $"user:{userId}";
        await db.Database.OpenConnectionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtext('HRProTools:account-email'), hashtext({key}))", ct);
        return new(db, key);
    }
    public async ValueTask DisposeAsync()
    {
        try { await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtext('HRProTools:account-email'), hashtext({key}))"); }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
