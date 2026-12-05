using System.Globalization;
using System.Net;
using HRProTools.Web.Components.Pages;
using HRProTools.Web.Data;
using HRProTools.Web.Security;
using HRProTools.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HRProTools.Tests;

public sealed partial class Phase4VacationRequestTests
{
    [Theory]
    [InlineData("12.00", "12")]
    [InlineData("0.00", "0")]
    [InlineData("18.00", "18")]
    [InlineData("12.50", "12.5")]
    [InlineData("0.25", "0.25")]
    public void VacationUiRemovesDecimalPaddingWithoutChangingFractionalBalances(string amount, string expected) =>
        Assert.Equal(expected, VacationDayText.Format(decimal.Parse(amount, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));

    [Fact]
    public async Task OperationalEmployeeSelectorTranslatesInPostgresAndPreservesRoleScopesAndOrdering()
    {
        await using var f = await RequestServiceFixture.CreateAsync(); var ids = await f.SeedAsync();
        Guid firstId, foreignId;
        await using (var db = f.CreateTenantDb())
        {
            var assignment = await db.EmploymentAssignments.SingleAsync();
            var otherCompany = await db.Companies.SingleAsync(x => x.Id != ids.CompanyId);
            var foreignDepartment = new Department { CompanyId = otherCompany.Id, Code = "OTHER", Name = "Otro departamento" };
            var foreignPosition = new Position { CompanyId = otherCompany.Id, Code = "OTHER", Name = "Otro cargo" };
            Employment Employee(string number, string name, Guid company) => new()
            {
                EmployeeNumber = number, CompanyId = company, StartDate = Monday,
                Person = new Person { Sex = "F", DocumentNumber = number, NormalizedDocumentNumber = number, GivenNames = name, FamilyNames = "Sintética" }
            };
            var first = Employee("101", "AAA", ids.CompanyId);
            var foreign = Employee("102", "ZZZ", otherCompany.Id);
            var closed = Employee("103", "Cerrada", ids.CompanyId); closed.Status = EmploymentStatuses.Closed;
            firstId = first.Id; foreignId = foreign.Id;
            db.AddRange(first, foreign, closed, foreignDepartment, foreignPosition);
            db.EmploymentAssignments.AddRange(
                new EmploymentAssignment { Employment = first, DepartmentId = assignment.DepartmentId, PositionId = assignment.PositionId, ValidFrom = Monday },
                new EmploymentAssignment { Employment = closed, DepartmentId = assignment.DepartmentId, PositionId = assignment.PositionId, ValidFrom = Monday },
                new EmploymentAssignment { Employment = foreign, Department = foreignDepartment, Position = foreignPosition, ValidFrom = Monday });
            await db.SaveChangesAsync();
        }
        var service = f.Scope.ServiceProvider.GetRequiredService<AbsenceService>();
        f.AuthenticateAs(f.HumanResourcesUser, AppRoles.HumanResources);
        Assert.Equal(new[] { firstId, ids.EmploymentId }, (await service.GetOperationalEmployeesAsync()).Select(x => x.Id));
        f.AuthenticateAs(f.ApproverUser, AppRoles.Approver);
        Assert.Equal(new[] { firstId, ids.EmploymentId }, (await service.GetOperationalEmployeesAsync()).Select(x => x.Id));
        f.AuthenticateAs(f.OutOfScopeHumanResourcesUser, AppRoles.HumanResources);
        Assert.Equal(foreignId, Assert.Single(await service.GetOperationalEmployeesAsync()).Id);
        f.AuthenticateAs(f.OtherDepartmentApproverUser, AppRoles.Approver);
        Assert.Empty(await service.GetOperationalEmployeesAsync());
    }

    [Fact]
    public async Task AbsenceAndVerifiedNoticePagesRenderActualScopedEmployeeSelector()
    {
        await using var f = await RequestServiceFixture.CreateAsync(); await f.SeedAsync();
        f.AuthenticateAs(f.HumanResourcesUser, AppRoles.HumanResources);
        await using var renderer = new HtmlRenderer(f.Scope.ServiceProvider, f.Scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var absences = await renderer.RenderComponentAsync<TenantAbsences>();
            var absenceHtml = WebUtility.HtmlDecode(absences.ToHtmlString());
            Assert.Contains("Registrar ausencia", absenceHtml); Assert.Contains("FIFO Prueba", absenceHtml);
            var notice = await renderer.RenderComponentAsync<TenantPermissionNotice>();
            var noticeHtml = WebUtility.HtmlDecode(notice.ToHtmlString());
            Assert.Contains("Verificar preaviso", noticeHtml); Assert.Contains("FIFO Prueba", noticeHtml);
        });
    }

    [Fact]
    public async Task VacationRequestPageShowsOwnLedgerBalanceAndRefreshesAfterReservationAndCancellation()
    {
        await using var f = await RequestServiceFixture.CreateAsync(); var ids = await f.SeedAsync();
        var requests = f.Scope.ServiceProvider.GetRequiredService<VacationRequestService>();
        Assert.Equal(new VacationBalance(24, 0, 8, 16), await requests.GetSelfBalanceAsync());
        async Task<string> Render()
        {
            await using var renderer = new HtmlRenderer(f.Scope.ServiceProvider, f.Scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
            return await renderer.Dispatcher.InvokeAsync(async () => WebUtility.HtmlDecode((await renderer.RenderComponentAsync<EmployeeVacationRequests>()).ToHtmlString()));
        }
        var initial = await Render();
        Assert.Contains("Saldo disponible", initial); Assert.Contains(">16 días<", initial); Assert.DoesNotContain("16.00", initial);
        var id = Guid.NewGuid(); await requests.CreateSelfAsync(id, Monday, Monday.AddDays(1));
        Assert.Equal(new VacationBalance(24, 2, 8, 14), await requests.GetSelfBalanceAsync());
        var reserved = await Render(); Assert.Contains(">14 días<", reserved); Assert.Contains(">2 días<", reserved);
        await requests.CancelSelfAsync(id);
        Assert.Equal(new VacationBalance(24, 0, 8, 16), await requests.GetSelfBalanceAsync());
        Assert.Contains(">16 días<", await Render());
        // A different authenticated employee must see their own ledger, not the first employee's.
        await using (var db = f.CreateTenantDb())
        {
            var another = new Employment { EmployeeNumber = "SELF-OTHER", CompanyId = ids.CompanyId, StartDate = Monday.AddYears(-1), Person = new Person { Sex = "M", DocumentNumber = "SELF-OTHER", NormalizedDocumentNumber = "SELFOTHER", GivenNames = "Otra", FamilyNames = "Persona" } };
            var period = new VacationPeriod { Employment = another, ReferenceStart = Monday.AddYears(-1), ReferenceEnd = Monday.AddDays(-1), AccruedOn = Monday, UseBy = Monday.AddYears(1), LegalDays = 30 };
            db.VacationMovements.Add(new VacationMovement { VacationPeriod = period, Type = VacationMovementTypes.Credit, LegalDays = 30, OperationKey = "self-balance-other" });
            await db.SaveChangesAsync();
            var global = f.Scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = await global.Users.SingleAsync(x => x.Id == f.OtherDepartmentApproverUser.Id);
            user.PersonId = another.PersonId; user.ActiveEmploymentId = another.Id; await global.SaveChangesAsync();
        }
        f.AuthenticateAs(f.OtherDepartmentApproverUser, AppRoles.Employee);
        Assert.Equal(30, (await requests.GetSelfBalanceAsync()).Available);
        f.AuthenticateAs(f.AdministratorUser, AppRoles.TenantAdministrator);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => requests.GetSelfBalanceAsync());
    }
}
