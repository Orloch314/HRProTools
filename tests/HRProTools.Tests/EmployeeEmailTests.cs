using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using HRProTools.Web.Data;
using HRProTools.Web.Security;
using HRProTools.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HRProTools.Tests;

public sealed class EmployeeEmailTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CorrectionBeforeOrAfterInvitationPreservesIdentityAndSendsOnlyToCorrectAddress(bool prepare, bool smtp)
    {
        await using var f = await Fixture.CreateAsync();
        f.Mail.Configured = smtp;
        var history = await f.HistoryAsync();
        string? oldLink = null, originalUser = null;
        if (prepare) { oldLink = (await f.InviteAsync()).InvitationLink; originalUser = (await f.UserAsync())!.Id; }
        await f.EditAsync(" Corrected@Example.Test ");
        var invite = await f.InviteAsync();
        Assert.Equal(smtp, invite.EmailSent);
        var user = (await f.UserAsync())!;
        if (originalUser is not null) Assert.Equal(originalUser, user.Id);
        Assert.Equal("corrected@example.test", user.Email);
        Assert.Equal(user.Email, user.UserName);
        Assert.Equal("CORRECTED@EXAMPLE.TEST", user.NormalizedEmail);
        Assert.Equal(user.NormalizedEmail, user.NormalizedUserName);
        Assert.False(user.EmailConfirmed); Assert.False(user.IsActive);
        Assert.Equal(smtp, user.InvitationSentAtUtc is not null);
        Assert.All(f.Mail.Messages.TakeLast(1), x => Assert.Equal("corrected@example.test", x.Recipient));
        if (oldLink is not null)
        {
            Assert.False((await f.AcceptAsync(oldLink)).Succeeded);
            // Changing only the email parameter on the old link cannot revive its token.
            var oldQuery = QueryHelpers.ParseQuery(new Uri(oldLink).Query); oldQuery["email"] = "corrected@example.test";
            Assert.False((await f.AcceptAsync(QueryHelpers.AddQueryString(oldLink.Split('?')[0], oldQuery.ToDictionary(x => x.Key, x => (string?)x.Value.ToString())))).Succeeded);
        }
        Assert.True((await f.AcceptAsync(invite.InvitationLink)).Succeeded);
        Assert.False((await f.AcceptAsync(invite.InvitationLink)).Succeeded);
        Assert.Equal(history, await f.HistoryAsync());
        Assert.Equal(1, await f.InScope(async sp => await sp.GetRequiredService<ApplicationDbContext>().Users.CountAsync(x => x.TenantId == f.Tenant.Id && x.PersonId == f.PersonId)));
        Assert.Equal("corrected@example.test", await f.ContactAsync());
    }

    [Fact]
    public async Task LegacyDivergentContactAndAccountIsRepairedByPersonWithoutCreatingAnotherUser()
    {
        await using var f = await Fixture.CreateAsync();
        var old = await f.InviteAsync(); var id = (await f.UserAsync())!.Id;
        await using (var local = f.Factory.Create(f.Tenant.SchemaName))
        { (await local.People.SingleAsync()).Email = "legacy-fixed@example.test"; await local.SaveChangesAsync(); }
        var next = await f.InviteAsync();
        Assert.Equal(id, (await f.UserAsync())!.Id);
        Assert.Equal("legacy-fixed@example.test", (await f.UserAsync())!.Email);
        Assert.True((await f.AcceptAsync(next.InvitationLink)).Succeeded);
        Assert.False((await f.AcceptAsync(old.InvitationLink)).Succeeded);
    }

    [Fact]
    public async Task ActiveChangeRequiresPossessionUpdatesBothStoresAndInvalidatesOldSessionsAndTokens()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ActivateAsync(); var original = (await f.UserAsync())!; var history = await f.HistoryAsync();
        var oldReset = await f.InScope(async sp => await sp.GetRequiredService<UserManager<ApplicationUser>>().GeneratePasswordResetTokenAsync((await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(original.Id))!));
        var principal = await f.InScope(async sp => await sp.GetRequiredService<SignInManager<ApplicationUser>>().CreateUserPrincipalAsync((await sp.GetRequiredService<UserManager<ApplicationUser>>().FindByIdAsync(original.Id))!));
        await f.EditAsync("verified@example.test");
        Assert.Equal(f.InitialEmail, (await f.UserAsync())!.Email);
        Assert.Equal(f.InitialEmail, await f.ContactAsync());
        var pending = await f.InScope(async sp => await sp.GetRequiredService<EmployeeAccessService>().GetAsync(f.EmploymentId));
        Assert.Equal("verified@example.test", pending!.PendingEmail);
        var link = f.Mail.VerificationLink();
        await f.EditAsync(f.InitialEmail); // An unrelated/general-data save preserves the pending change.
        Assert.Equal("verified@example.test", (await f.InScope(async sp => await sp.GetRequiredService<EmployeeAccessService>().GetAsync(f.EmploymentId)))!.PendingEmail);
        Assert.True((await f.ConfirmAsync(link)).Succeeded);
        Assert.False((await f.ConfirmAsync(link)).Succeeded);
        var user = (await f.UserAsync())!;
        Assert.Equal(original.Id, user.Id); Assert.Equal(original.PersonId, user.PersonId); Assert.Equal(original.ActiveEmploymentId, user.ActiveEmploymentId);
        Assert.Equal("verified@example.test", user.Email); Assert.Equal("verified@example.test", user.UserName);
        Assert.Equal("VERIFIED@EXAMPLE.TEST", user.NormalizedEmail); Assert.Equal(user.NormalizedEmail, user.NormalizedUserName);
        Assert.True(user.EmailConfirmed); Assert.True(user.IsActive); Assert.NotEqual(original.SecurityStamp, user.SecurityStamp);
        Assert.Equal(user.Email, await f.ContactAsync()); Assert.Equal(history, await f.HistoryAsync());
        await f.InScope(async sp =>
        {
            var manager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.Null(await manager.FindByNameAsync(f.InitialEmail));
            var current = (await manager.FindByNameAsync("verified@example.test"))!;
            Assert.True((await sp.GetRequiredService<SignInManager<ApplicationUser>>().CheckPasswordSignInAsync(current, Fixture.Password, false)).Succeeded);
            Assert.Equal(new[] { AppRoles.Approver, AppRoles.Employee }, (await manager.GetRolesAsync(current)).Order().ToArray());
            Assert.False(await manager.VerifyUserTokenAsync(current, manager.Options.Tokens.PasswordResetTokenProvider, UserManager<ApplicationUser>.ResetPasswordTokenPurpose, oldReset));
            Assert.Null(await sp.GetRequiredService<SignInManager<ApplicationUser>>().ValidateSecurityStampAsync(principal));
            return true;
        });
        Assert.Contains(f.Mail.Messages, x => x.Recipient == f.InitialEmail && x.Subject.Contains("confirmado"));
        Assert.DoesNotContain(Fixture.Password, f.Mail.Messages.Last().Html);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.InviteAsync());
    }

    [Fact]
    public async Task ReplacedInvalidExpiredAndReplayedConfirmationsCannotChangeAccount()
    {
        await using var f = await Fixture.CreateAsync(); await f.ActivateAsync();
        await f.RequestAsync("first@example.test"); var first = f.Mail.VerificationLink();
        await f.RequestAsync("second@example.test"); var second = f.Mail.VerificationLink();
        Assert.False((await f.ConfirmAsync(first)).Succeeded);
        Assert.False((await f.ConfirmAsync(second + "broken")).Succeeded);
        await f.InScope(async sp =>
        {
            var manager = sp.GetRequiredService<UserManager<ApplicationUser>>(); var user = (await manager.FindByIdAsync((await f.UserAsync())!.Id))!;
            var pending = (await sp.GetRequiredService<EmployeeIdentityEmailService>().PendingAsync(user))!;
            Assert.True((await manager.SetAuthenticationTokenAsync(user, EmployeeIdentityEmailService.Provider, EmployeeIdentityEmailService.PendingName,
                JsonSerializer.Serialize(pending with { RequestedAtUtc = DateTimeOffset.UtcNow.AddHours(-25) }))).Succeeded);
            return true;
        });
        Assert.False((await f.ConfirmAsync(second)).Succeeded);
        Assert.Equal(f.InitialEmail, (await f.UserAsync())!.Email);
        await f.RequestAsync("second@example.test");
        Assert.True((await f.ConfirmAsync(f.Mail.VerificationLink())).Succeeded);
        Assert.False((await f.ConfirmAsync(second)).Succeeded);
    }

    [Fact]
    public async Task SmtpFailureKeepsCorrectedAddressPendingVerificationAndAccurateDeliveryState()
    {
        await using var f = await Fixture.CreateAsync(); await f.InviteAsync();
        f.Mail.Fail = true; await f.EditAsync("retry@example.test"); var result = await f.InviteAsync();
        Assert.False(result.EmailSent); Assert.Equal("retry@example.test", await f.ContactAsync());
        Assert.Equal("retry@example.test", (await f.UserAsync())!.Email); Assert.Null((await f.UserAsync())!.InvitationSentAtUtc);
        var info = await f.InScope(async sp => await sp.GetRequiredService<EmployeeAccessService>().GetAsync(f.EmploymentId));
        Assert.Contains("no confirmado", info!.InvitationStatus);
        f.Mail.Fail = false; await f.ActivateAsync(); var before = (await f.UserAsync())!.Email;
        f.Mail.Fail = true; var request = await f.RequestAsync("pending@example.test");
        Assert.False(request.EmailSent); Assert.Contains("guardado", request.Message);
        Assert.Equal(before, (await f.UserAsync())!.Email);
        Assert.Equal("pending@example.test", (await f.InScope(async sp => await sp.GetRequiredService<EmployeeAccessService>().GetAsync(f.EmploymentId)))!.PendingEmail);
        f.Mail.Fail = false; await f.RequestAsync("pending@example.test"); var link = f.Mail.VerificationLink();
        f.Mail.Fail = true; Assert.True((await f.ConfirmAsync(link)).Succeeded); // Previous-address notice failure never reverts the confirmed change.
        Assert.Equal("pending@example.test", await f.ContactAsync());
    }

    [Fact]
    public async Task TenantRoleDuplicateAndFormatChecksRejectWithoutChangingData()
    {
        await using var f = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.EditAsync("bad-email"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.EditAsync(f.ForeignEmail));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.InScope(sp => sp.GetRequiredService<EmployeeAccessService>().InviteAsync(f.ForeignEmploymentId)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.InScope(sp => sp.GetRequiredService<EmployeeIdentityEmailService>().UpdatePersonAsync(f.OtherTenant, f.ForeignEmploymentId, f.Admin.Id, "Other", "Person", "new@example.test", "")));
        f.Authentication.UserId = f.AdminOther.Id;
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.InScope(sp => sp.GetRequiredService<EmployeeAccessService>().InviteAsync(f.EmploymentId)));
        f.Authentication.UserId = f.Admin.Id; f.Authentication.Role = AppRoles.HumanResources;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.EditAsync("new@example.test"));
        Assert.Equal(f.InitialEmail, await f.ContactAsync());
    }

    [Fact]
    public async Task EmailOnlyNeverAutomaticallyAssociatesAnExistingUnlinkedAccount()
    {
        await using var f = await Fixture.CreateAsync();
        await f.InScope(async sp =>
        {
            var manager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.True((await manager.CreateAsync(new ApplicationUser { Email = f.InitialEmail, UserName = f.InitialEmail, TenantId = f.Tenant.Id })).Succeeded);
            return true;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.InviteAsync());
        Assert.Null(await f.UserAsync());
    }

    [Fact]
    public async Task RepeatedResendsPreserveAccountRolesAndInvalidateEveryEarlierLink()
    {
        await using var f = await Fixture.CreateAsync(); var one = await f.InviteAsync(); var id = (await f.UserAsync())!.Id;
        var two = await f.InviteAsync(); var three = await f.InviteAsync();
        Assert.False((await f.AcceptAsync(one.InvitationLink)).Succeeded); Assert.False((await f.AcceptAsync(two.InvitationLink)).Succeeded);
        Assert.True((await f.AcceptAsync(three.InvitationLink)).Succeeded); Assert.Equal(id, (await f.UserAsync())!.Id);
        Assert.Single(f.Mail.Messages.Select(x => x.Recipient).Distinct());
    }

    [Fact]
    public async Task PendingAddressIsReservedAndTwoConcurrentConfirmationsHaveOnlyOneWinner()
    {
        await using var f = await Fixture.CreateAsync(); await f.ActivateAsync(); await f.RequestAsync("reserved@example.test"); var link = f.Mail.VerificationLink();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.InScope(sp => sp.GetRequiredService<EmployeeIdentityEmailService>().RequestSelfAsync(f.AdminOther.Id, "reserved@example.test")));
        var results = await Task.WhenAll(f.ConfirmAsync(link), f.ConfirmAsync(link));
        Assert.Single(results, x => x.Succeeded);
        Assert.Equal("reserved@example.test", (await f.UserAsync())!.Email);
    }

    [Fact]
    public async Task RealHttpConfirmationRequiresPostAndNewEmailCanLoginWhileOldEmailCannot()
    {
        await using var f = await Fixture.CreateAsync(); await f.ActivateAsync(); await f.RequestAsync("http-verified@example.test");
        var link = new Uri(f.Mail.VerificationLink());
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var source = Path.Combine(root, "src", "HRProTools.Web");
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = source, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(source, "bin", "Release", "net10.0", "HRProTools.Web.dll"));
        foreach (var (key, value) in new Dictionary<string,string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production", ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}",
            ["ConnectionStrings__DefaultConnection"] = f.Connection, ["DataProtection__KeyPath"] = f.KeyPath,
            ["Database__ApplyMigrations"] = "false", ["Logging__LogLevel__Default"] = "Warning",
            ["Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command"] = "Warning"
        }) start.Environment[key] = value;
        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(15) };
            var cookies = new Dictionary<string,string>();
            async Task<HttpResponseMessage> Send(string path, Dictionary<string,string>? form = null)
            {
                var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, path);
                request.Headers.Host = "app.hrprotools.com"; request.Headers.Add("X-Forwarded-Proto", "https");
                if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(x => x.Key + "=" + x.Value)));
                if (form is not null) request.Content = new FormUrlEncodedContent(form);
                var response = await client.SendAsync(request);
                if (response.Headers.TryGetValues("Set-Cookie", out var values)) foreach (var value in values)
                { var pair = value.Split(';')[0].Split('=', 2); cookies[pair[0]] = pair[1]; }
                return response;
            }
            var ready = false;
            for (var i = 0; i < 60 && !process.HasExited; i++)
            {
                try { using var probe = await Send("/health"); if (probe.IsSuccessStatusCode) { ready = true; break; } }
                catch (HttpRequestException) { }
                await Task.Delay(150);
            }
            Assert.True(ready, "Isolated QA web application did not start.");
            using var landing = await Send(link.PathAndQuery); Assert.Equal(HttpStatusCode.OK, landing.StatusCode);
            Assert.Equal(f.InitialEmail, (await f.UserAsync())!.Email); // Mail scanners/GET cannot consume the link.
            var form = ReadForm(await landing.Content.ReadAsStringAsync());
            using var confirmed = await Send(link.PathAndQuery, form);
            Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
            Assert.Equal("http-verified@example.test", (await f.UserAsync())!.Email);
            Assert.DoesNotContain(cookies.Keys, x => x == ".AspNetCore.Identity.Application"); // Confirmation alone never signs the user in.
            using var login = await Send("/Account/Login"); var loginForm = ReadForm(await login.Content.ReadAsStringAsync());
            loginForm["Input.Email"] = "http-verified@example.test"; loginForm["Input.Password"] = Fixture.Password; loginForm["Input.RememberMe"] = "false";
            using var logged = await Send("/Account/Login", loginForm); Assert.Equal(HttpStatusCode.Redirect, logged.StatusCode);
            using var own = await Send("/empleado"); Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            cookies.Clear();
            using var oldLogin = await Send("/Account/Login"); var oldForm = ReadForm(await oldLogin.Content.ReadAsStringAsync());
            oldForm["Input.Email"] = f.InitialEmail; oldForm["Input.Password"] = Fixture.Password; oldForm["Input.RememberMe"] = "false";
            using var denied = await Send("/Account/Login", oldForm); Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
            Assert.DoesNotContain(cookies.Keys, x => x == ".AspNetCore.Identity.Application");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.DoesNotContain(Fixture.Password, await stdout); Assert.DoesNotContain(Fixture.Password, await stderr);
        }
    }

    private static Dictionary<string,string> ReadForm(string html)
    {
        var fields = new Dictionary<string,string>();
        foreach (Match input in Regex.Matches(html, "<input\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var attrs = Regex.Matches(input.Value, "([\\w:-]+)=\"([^\"]*)\"").Cast<Match>()
                .ToDictionary(x => x.Groups[1].Value, x => WebUtility.HtmlDecode(x.Groups[2].Value));
            if (attrs.TryGetValue("name", out var name)) fields[name] = attrs.GetValueOrDefault("value", "");
        }
        return fields;
    }

    private sealed record Message(string Recipient, string Subject, string Html);
    private sealed class CapturedMail : INotificationEmailTransport
    {
        public bool Configured = true, Fail;
        public List<Message> Messages { get; } = [];
        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(Configured);
        public Task SendAsync(string to, string subject, string html, CancellationToken ct = default)
        { if (Fail) throw new IOException("Synthetic SMTP failure"); lock (Messages) Messages.Add(new(to, subject, html)); return Task.CompletedTask; }
        public string VerificationLink() => WebUtility.HtmlDecode(Regex.Match(Messages.Last(x => x.Subject.Contains("Verifique")).Html, "href=\"([^\"]+)\"").Groups[1].Value);
    }
    private sealed class Auth : AuthenticationStateProvider
    {
        public string UserId = "", Role = AppRoles.TenantAdministrator;
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, UserId), new Claim(ClaimTypes.Role, Role)], "Synthetic"))));
    }
    private sealed class Nav : NavigationManager { public Nav() => Initialize("https://email-qa.example.test/", "https://email-qa.example.test/"); }
    private sealed class Fixture : IAsyncDisposable
    {
        public const string Password = "Synthetic#Email2026Safe";
        public required ServiceProvider Services;
        public required TenantDbContextFactory Factory;
        public required Tenant Tenant, OtherTenant;
        public required ApplicationUser Admin, AdminOther;
        public required Auth Authentication;
        public required CapturedMail Mail;
        public required string KeyPath, Connection;
        public Guid PersonId, EmploymentId, ForeignEmploymentId;
        public string InitialEmail = $"wrong-{Guid.NewGuid():N}@example.test", ForeignEmail = $"other-{Guid.NewGuid():N}@example.test";
        public async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> action) { await using var scope = Services.CreateAsyncScope(); return await action(scope.ServiceProvider); }
        public Task<EmployeeInvitationResult> InviteAsync() => InScope(sp => sp.GetRequiredService<EmployeeAccessService>().InviteAsync(EmploymentId));
        public Task<EmployeeEmailResult> EditAsync(string email) => InScope(sp => sp.GetRequiredService<TenantDataService>().UpdatePersonAsync(EmploymentId, "Synthetic", "Employee", email, ""));
        public Task<EmployeeEmailResult> RequestAsync(string email) => InScope(sp => sp.GetRequiredService<EmployeeAccessService>().ChangeEmailAsync(EmploymentId, email));
        public Task<ApplicationUser?> UserAsync() => InScope(async sp => await sp.GetRequiredService<ApplicationDbContext>().Users.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == Tenant.Id && x.PersonId == PersonId));
        public Task<InvitationAcceptanceResult> AcceptAsync(string link)
        { var q = QueryHelpers.ParseQuery(new Uri(link).Query); return InScope(sp => sp.GetRequiredService<InvitationAcceptanceService>().AcceptAsync(q["email"], q["code"], Password)); }
        public Task<InvitationAcceptanceResult> ConfirmAsync(string link)
        { var q = QueryHelpers.ParseQuery(new Uri(link).Query); return InScope(sp => sp.GetRequiredService<EmployeeIdentityEmailService>().ConfirmAsync(q["userId"], q["email"], q["code"])); }
        public async Task ActivateAsync() { Assert.True((await AcceptAsync((await InviteAsync()).InvitationLink)).Succeeded); await InScope(async sp => { var m = sp.GetRequiredService<UserManager<ApplicationUser>>(); Assert.True((await m.AddToRoleAsync((await m.FindByIdAsync((await UserAsync())!.Id))!, AppRoles.Approver)).Succeeded); return true; }); }
        public async Task<string> ContactAsync() { await using var db = Factory.Create(Tenant.SchemaName); return await db.People.Where(x => x.Id == PersonId).Select(x => x.Email).SingleAsync(); }
        public async Task<string> HistoryAsync()
        {
            await using var db = Factory.Create(Tenant.SchemaName);
            var employment = await db.Employments.Where(x => x.Id == EmploymentId).Select(x => new { x.Id, x.PersonId, x.EmployeeNumber, x.CompanyId, x.StartDate }).SingleAsync();
            var labor = await db.EmploymentAssignments.Select(x => new { x.Id, x.EmploymentId, x.DepartmentId, x.PositionId, x.ValidFrom, x.ValidTo }).ToListAsync();
            var salary = await db.SalaryHistory.Select(x => new { x.Id, x.EmploymentId, x.GrossSalary, x.ValidFrom, x.ValidTo }).ToListAsync();
            return JsonSerializer.Serialize(new { employment, labor, salary });
        }
        public static async Task<Fixture> CreateAsync()
        {
            var connection = Environment.GetEnvironmentVariable("HRPROTOOLS_EMAIL_TEST_CONNECTION"); Assert.False(string.IsNullOrWhiteSpace(connection), "Set HRPROTOOLS_EMAIL_TEST_CONNECTION to isolated local QA database.");
            Assert.Contains("_qa", new Npgsql.NpgsqlConnectionStringBuilder(connection).Database);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["ConnectionStrings:DefaultConnection"] = connection, ["Application:PublicBaseUrl"] = "https://email-qa.example.test" }).Build();
            var services = new ServiceCollection(); var auth = new Auth(); var mail = new CapturedMail();
            var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
            var keys = Path.Combine(root, "artifacts", "email-qa", "keys-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(keys);
            services.AddLogging(); services.AddDataProtection().SetApplicationName("HRProTools").PersistKeysToFileSystem(new DirectoryInfo(keys)); services.AddSingleton<IConfiguration>(configuration);
            services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(connection, x => x.MigrationsHistoryTable("__ef_migrations_history", "auth")));
            services.AddAuthentication(IdentityConstants.ApplicationScheme).AddIdentityCookies();
            services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
            services.AddIdentityCore<ApplicationUser>(options => { options.Password.RequiredLength = 12; options.SignIn.RequireConfirmedAccount = true; })
                .AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>().AddSignInManager().AddDefaultTokenProviders();
            services.AddAuthorizationBuilder().AddPolicy(AppPolicies.TenantAdministration, p => p.RequireRole(AppRoles.TenantAdministrator));
            services.AddSingleton<AuthenticationStateProvider>(auth); services.AddSingleton<NavigationManager, Nav>();
            services.AddSingleton<INotificationEmailTransport>(mail); services.AddSingleton<TenantDbContextFactory>();
            services.AddScoped<CurrentTenantService>(); services.AddScoped<EmployeeIdentityEmailService>(); services.AddScoped<EmployeeAccessService>(); services.AddScoped<TenantDataService>(); services.AddScoped<InvitationAcceptanceService>();
            var provider = services.BuildServiceProvider();
            var tenant = new Tenant { Code = Guid.NewGuid().ToString("N"), Name = "Synthetic email QA", Status = TenantStatuses.Active }; tenant.SchemaName = TenantSchemaNames.For(tenant.Id);
            var other = new Tenant { Code = Guid.NewGuid().ToString("N"), Name = "Synthetic other tenant", Status = TenantStatuses.Active }; other.SchemaName = TenantSchemaNames.For(other.Id);
            ApplicationUser Administrator(Tenant t) => new() { Email = $"admin-{Guid.NewGuid():N}@example.test", TenantId = t.Id, EmailConfirmed = true, IsActive = true };
            var admin = Administrator(tenant); admin.UserName = admin.Email; var adminOther = Administrator(other); adminOther.UserName = adminOther.Email;
            var f = new Fixture { Services = provider, Factory = provider.GetRequiredService<TenantDbContextFactory>(), Tenant = tenant, OtherTenant = other, Admin = admin, AdminOther = adminOther, Authentication = auth, Mail = mail, KeyPath = keys, Connection = connection! };
            await f.InScope(async sp =>
            {
                var db = sp.GetRequiredService<ApplicationDbContext>(); await db.Database.MigrateAsync(); db.Tenants.AddRange(tenant, other); await db.SaveChangesAsync();
#pragma warning disable EF1003
                foreach (var t in new[] { tenant, other }) { Assert.True(TenantSchemaNames.IsValid(t.SchemaName)); await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA \"" + t.SchemaName + "\""); }
#pragma warning restore EF1003
                await IdentitySeeder.SeedAsync(sp, configuration, rolesOnly: true); var manager = sp.GetRequiredService<UserManager<ApplicationUser>>();
                foreach (var a in new[] { admin, adminOther }) { Assert.True((await manager.CreateAsync(a, Password)).Succeeded); Assert.True((await manager.AddToRoleAsync(a, AppRoles.TenantAdministrator)).Succeeded); }
                return true;
            });
            auth.UserId = admin.Id;
            foreach (var t in new[] { tenant, other })
            {
                await using var db = f.Factory.Create(t.SchemaName); await db.Database.MigrateAsync();
                var company = new Company { Code = "EMP-0001", LegalName = "Synthetic", TaxId = "Synthetic" };
                var department = new Department { Company = company, Code = "DEP-0001", Name = "Synthetic" };
                var position = new Position { Company = company, Code = "CAR-0001", Name = "Synthetic" };
                var schedule = new WorkSchedule { Name = "Synthetic", StartTime = new(8,0), EndTime = new(17,0) };
                db.AddRange(company, department, position, schedule); await db.SaveChangesAsync();
                if (t == tenant)
                {
                    await f.InScope(sp => sp.GetRequiredService<TenantDataService>().CreateEmployeeAsync(new EmployeeForm { Sex = "F", DocumentNumber = "EMAILQA", GivenNames = "Synthetic", FamilyNames = "Employee", Email = f.InitialEmail, CompanyId = company.Id, DepartmentId = department.Id, PositionId = position.Id, WorkScheduleId = schedule.Id, GrossSalary = 1000000, StartDate = new(2026,1,1) }));
                    var e = await db.Employments.SingleAsync(); f.PersonId = e.PersonId; f.EmploymentId = e.Id;
                }
                else
                {
                    var person = new Person { Sex = "M", DocumentNumber = "FOREIGN", NormalizedDocumentNumber = "FOREIGN", GivenNames = "Foreign", FamilyNames = "Synthetic", Email = f.ForeignEmail };
                    var employment = new Employment { Person = person, Company = company, EmployeeNumber = "1", StartDate = new(2026,1,1) }; db.Add(employment); await db.SaveChangesAsync(); f.ForeignEmploymentId = employment.Id;
                    await f.InScope(async sp => { var m = sp.GetRequiredService<UserManager<ApplicationUser>>(); Assert.True((await m.CreateAsync(new ApplicationUser { Email = f.ForeignEmail, UserName = f.ForeignEmail, TenantId = other.Id, PersonId = person.Id })).Succeeded); return true; });
                }
            }
            return f;
        }
        public async ValueTask DisposeAsync()
        {
            await InScope(async sp =>
            {
                var db = sp.GetRequiredService<ApplicationDbContext>(); var ids = new[] { Tenant.Id, OtherTenant.Id };
                await db.OperationLogs.Where(x => x.TenantId != null && ids.Contains(x.TenantId.Value)).ExecuteDeleteAsync();
                await db.Users.Where(x => x.TenantId != null && ids.Contains(x.TenantId.Value)).ExecuteDeleteAsync();
                await db.Tenants.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
#pragma warning disable EF1003
                foreach (var t in new[] { Tenant, OtherTenant }) { Assert.True(TenantSchemaNames.IsValid(t.SchemaName)); await db.Database.ExecuteSqlRawAsync("DROP SCHEMA \"" + t.SchemaName + "\" CASCADE"); }
#pragma warning restore EF1003
                return true;
            });
            await Services.DisposeAsync();
        }
    }
}
