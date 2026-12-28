using AMPay.Domain.Credit;
using AMPay.Domain.Entities;
using AMPay.Domain.Enums;
using AMPay.Domain.Netcash;
using AMPay.Domain.Validation;
using AMPay.Infrastructure.Credit;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Identity;
using AMPay.Web.Models;
using AMPay.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace AMPay.Web.Controllers;

/// <summary>
/// Client onboarding.
/// <para>
/// The capture follows the Maxmoney tab order, but as one wizard over a single aggregate
/// rather than thirteen independent forms. The client record is created at the end of the
/// General step and every later step edits that record, so a half-finished capture survives
/// the operator closing the browser instead of being lost.
/// </para>
/// </summary>
[Authorize(Policy = AppPolicies.CanCapture)]
public partial class ClientsController : Controller
{
    private readonly AppDbContext _db;
    private readonly ICurrentTenant _tenant;
    private readonly INetcashValidationService _validation;
    private readonly IAffordabilityService _affordability;
    private readonly AMPay.Domain.Documents.IDocumentStore _store;
    private readonly ICreditBureauClient _bureau;
    private readonly ScreeningService _screening;
    private readonly ILogger<ClientsController> _log;

    public ClientsController(
        AppDbContext db,
        ICurrentTenant tenant,
        INetcashValidationService validation,
        IAffordabilityService affordability,
        AMPay.Domain.Documents.IDocumentStore store,
        ICreditBureauClient bureau,
        ScreeningService screening,
        ILogger<ClientsController> log)
    {
        _screening = screening;
        _db = db;
        _tenant = tenant;
        _validation = validation;
        _affordability = affordability;
        _store = store;
        _bureau = bureau;
        _log = log;
    }

    // ---------------------------------------------------------------- list

    public async Task<IActionResult> Index(string? q, ClientStatus? status,
        [FromServices] IMemoryCache cache)
    {
        ViewData["Title"] = "Clients";
        await _tenant.LoadAsync();

        if (_tenant.TenantId is null && !_tenant.IsPlatformUser)
            return TenantNotSelected();

        // The automatic recheck, for a system whose daily job is off because the database sleeps:
        // opening the client list works through the stale results a few at a time instead.
        if (_tenant.TenantId is { } recheckTenant)
        {
            var key = $"screening-recheck:{recheckTenant}";
            if (!cache.TryGetValue(key, out _))
            {
                cache.Set(key, true, TimeSpan.FromHours(1));
                await _screening.RecheckStaleAsync(recheckTenant, DateTime.UtcNow, max: 25);
            }
        }

        var query = _db.Clients.AsNoTracking().AsQueryable();

        if (_tenant.TenantId is not null)
            query = query.Where(c => c.TenantId == _tenant.TenantId);

        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(c =>
                c.FirstName.Contains(term) ||
                c.Surname.Contains(term) ||
                c.ClientNumber.Contains(term) ||
                c.IdNumber.Contains(term));
        }

        if (status is not null) query = query.Where(c => c.Status == status);

        ViewBag.Query = q;
        ViewBag.Status = status;

        var clients = await query
            .OrderByDescending(c => c.CreatedUtc)
            .Take(200)
            .Include(c => c.Mandates)
            .ToListAsync();

        // The latest good-to-go flag of each client listed.
        var ids = clients.Select(c => c.Id).ToList();
        var screenings = await _db.ClientScreenings.AsNoTracking()
            .Where(s => ids.Contains(s.ClientId))
            .Select(s => new { s.ClientId, s.CheckedUtc, s.Outcome })
            .ToListAsync();
        ViewBag.Flags = screenings.GroupBy(s => s.ClientId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CheckedUtc).First().Outcome);

        return View(clients);
    }

    // ------------------------------------------------------------- step 1

    [HttpGet]
    public async Task<IActionResult> Create()
    {
        ViewData["Title"] = "New client";
        await _tenant.LoadAsync();

        if (_tenant.TenantId is null) return TenantNotSelected();

        return View("General", new GeneralStepModel
        {
            ClientNumber = await NextClientNumberAsync(_tenant.TenantId.Value)
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxPhotoBytes * 2)]
    public async Task<IActionResult> General(GeneralStepModel model, IFormFile? photo, string? captured)
    {
        ViewData["Title"] = model.ClientId is null ? "New client" : "General details";
        await _tenant.LoadAsync();

        if (_tenant.TenantId is null) return TenantNotSelected();
        var tenantId = _tenant.TenantId.Value;

        await ValidateIdentityAsync(model);

        if (!ModelState.IsValid)
        {
            if (model.ClientId is not null) await PopulateWizardAsync(model.ClientId.Value);
            return View("General", model);
        }

        Client client;

        if (model.ClientId is null)
        {
            // Field 101 must be unique in the tenant Netcash masterfile.
            var number = string.IsNullOrWhiteSpace(model.ClientNumber)
                ? await NextClientNumberAsync(tenantId)
                : model.ClientNumber.Trim();

            if (await _db.Clients.AnyAsync(c => c.TenantId == tenantId && c.ClientNumber == number))
            {
                ModelState.AddModelError(nameof(model.ClientNumber),
                    "That client number is already in use for this customer account.");
                return View("General", model);
            }

            client = new Client
            {
                TenantId = tenantId,
                ClientNumber = number,
                CreatedByUserId = User.Identity?.Name,
                Status = ClientStatus.Draft
            };
            _db.Clients.Add(client);
        }
        else
        {
            client = await LoadClientAsync(model.ClientId.Value)
                     ?? throw new InvalidOperationException("Client not found.");
        }

        client.Title = model.Title;
        client.FirstName = model.FirstName.Trim();
        client.MiddleNames = model.MiddleNames?.Trim();
        client.Surname = model.Surname.Trim();
        client.IdNumber = model.IdNumber.Trim();
        client.IsSaIdNumber = model.IsSaIdNumber;
        client.DateOfBirth = model.DateOfBirth;
        client.Gender = model.Gender;
        client.MaritalStatus = model.MaritalStatus;
        client.Nationality = model.Nationality;
        client.PreferredLanguage = model.PreferredLanguage;
        client.UpdatedUtc = DateTime.UtcNow;

        // An SA ID number already carries date of birth and gender; fill them rather than
        // asking the operator to retype what the number states.
        if (client.IsSaIdNumber && SaIdNumber.IsValid(client.IdNumber))
        {
            if (client.DateOfBirth is null &&
                SaIdNumber.TryParseDateOfBirth(client.IdNumber, out var dob))
                client.DateOfBirth = dob;

            client.Gender ??= SaIdNumber.GetGender(client.IdNumber);

            // Digit 11 says citizen or permanent resident. A resident is not "South African" by nationality.
            var citizen = SaIdNumber.IsCitizen(client.IdNumber);
            if (citizen == true && string.IsNullOrWhiteSpace(client.Nationality)) client.Nationality = "South African";
            else if (citizen == false && client.Nationality == "South African") client.Nationality = null;
        }

        await _db.SaveChangesAsync();

        // The photograph is optional here: taken at registration while the client is at the desk,
        // or later on its own step. A bad picture never loses the details just saved.
        var (photoBytes, photoType, photoError) = await ReadPhotoAsync(photo, captured);
        if (photoBytes is not null) await StorePhotoAsync(client, photoBytes, photoType!);
        if (photoError is not null) TempData["Error"] = photoError;

        TempData["Success"] = "General details saved.";
        return RedirectToAction(nameof(Employment), new { id = client.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Edit(Guid id)
    {
        ViewData["Title"] = "General details";
        var client = await LoadClientAsync(id);
        if (client is null) return NotFound();

        await PopulateWizardAsync(id);

        return View("General", new GeneralStepModel
        {
            ClientId = client.Id,
            ClientNumber = client.ClientNumber,
            Title = client.Title,
            FirstName = client.FirstName,
            MiddleNames = client.MiddleNames,
            Surname = client.Surname,
            IdNumber = client.IdNumber,
            IsSaIdNumber = client.IsSaIdNumber,
            DateOfBirth = client.DateOfBirth,
            Gender = client.Gender,
            MaritalStatus = client.MaritalStatus,
            Nationality = client.Nationality,
            PreferredLanguage = client.PreferredLanguage
        });
    }

    // ------------------------------------------------------------- step 2

    [HttpGet]
    public async Task<IActionResult> Employment(Guid id)
    {
        ViewData["Title"] = "Employment";
        var client = await LoadClientAsync(id, c => c.Employment);
        if (client is null) return NotFound();

        await PopulateWizardAsync(id);
        await PopulateEmployersAsync(client.TenantId, client.Employment?.EmployerId);

        var e = client.Employment;
        return View(new EmploymentStepModel
        {
            ClientId = id,
            EmployerId = e?.EmployerId,
            PayPoint = e?.PayPoint,
            PayPointNumber = e?.PayPointNumber,
            OtherEmployerReference = e?.OtherEmployerReference,
            ContractExpiryDate = e?.ContractExpiryDate,
            YearsAtPreviousEmployer = e?.YearsAtPreviousEmployer,
            WorkTelephoneNotAvailable = e?.WorkTelephoneNotAvailable ?? false,
            EmployerName = e?.EmployerName,
            Occupation = e?.Occupation,
            Department = e?.Department,
            EmployeeNumber = e?.EmployeeNumber,
            EmploymentType = e?.EmploymentType,
            EmployedSince = e?.EmployedSince,
            WorkTelephone = e?.WorkTelephone,
            SupervisorName = e?.SupervisorName,
            PayFrequency = e?.PayFrequency,
            SalaryDay = e?.SalaryDay
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Employment(EmploymentStepModel model)
    {
        ViewData["Title"] = "Employment";
        var client = await LoadClientAsync(model.ClientId, c => c.Employment);
        if (client is null) return NotFound();

        var adding = model.EmployerMode == "new";
        if (adding && string.IsNullOrWhiteSpace(model.EmployerName))
            ModelState.AddModelError(nameof(model.EmployerName), "Enter the new employer's name.");
        // Someone in a job works for someone: in select mode that someone must be picked.
        if (!adding && model.EmployerId is null && model.EmploymentType is "Permanent" or "Contract" or "Temporary"
            && await _db.Employers.AnyAsync(x => x.TenantId == client.TenantId && x.IsActive))
            ModelState.AddModelError(nameof(model.EmployerId), "Select the employer, or choose Add a new employer.");

        // Only fixed-term work ends on a date. A permanent job carries no expiry, whatever was typed before.
        if (!EmploymentStepModel.FixedTermTypes.Contains(model.EmploymentType)) model.ContractExpiryDate = null;

        if (!ModelState.IsValid)
        {
            await PopulateWizardAsync(model.ClientId);
            await PopulateEmployersAsync(client.TenantId, model.EmployerId);
            return View(model);
        }

        var e = GetOrCreate(client.Employment, _db.ClientEmployments,
            () => new ClientEmployment { ClientId = client.Id });
        client.Employment = e;

        // Picked from the list, or added to it (matched first, so the same company is never on
        // the list twice) - the next client at the same company picks it instead of typing it.
        var employer = await EmployerDirectory.ResolveAsync(
            _db, client.TenantId, adding ? null : model.EmployerId, model.EmployerName, model.PayPoint);
        if (employer is not null && _db.Entry(employer).State == EntityState.Added)
        {
            employer.PayFrequency = model.PayFrequency;
            employer.SalaryDay = model.SalaryDay;
            employer.Telephone = model.NewEmployerTelephone?.Trim();
            employer.ContactPerson = model.NewEmployerContact?.Trim();
            TempData["Info"] = $"{employer.DisplayName} added to your employer list.";
        }
        else if (adding && employer is not null)
        {
            TempData["Info"] = $"{employer.DisplayName} was already on your employer list, so that entry was used.";
        }

        e.EmployerId = employer?.Id;
        e.PayPoint = model.PayPoint?.Trim() ?? employer?.PayPoint;
        e.PayPointNumber = model.PayPointNumber?.Trim();
        e.OtherEmployerReference = model.OtherEmployerReference?.Trim();
        e.ContractExpiryDate = model.ContractExpiryDate;
        e.YearsAtPreviousEmployer = model.YearsAtPreviousEmployer;
        e.WorkTelephoneNotAvailable = model.WorkTelephoneNotAvailable;
        model.EmployerName = employer?.Name ?? model.EmployerName;
        model.PayFrequency ??= employer?.PayFrequency;
        model.SalaryDay ??= employer?.SalaryDay;

        e.EmployerName = model.EmployerName;
        e.Occupation = model.Occupation;
        e.Department = model.Department;
        e.EmployeeNumber = model.EmployeeNumber;
        e.EmploymentType = model.EmploymentType;
        e.EmployedSince = model.EmployedSince;
        e.WorkTelephone = model.WorkTelephone;
        e.SupervisorName = model.SupervisorName;
        e.PayFrequency = model.PayFrequency;
        e.SalaryDay = model.SalaryDay;

        client.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Employment details saved.";
        return RedirectToAction(nameof(Financial), new { id = client.Id });
    }

    // ------------------------------------------------------------- step 3

    [HttpGet]
    public async Task<IActionResult> Financial(Guid id)
    {
        ViewData["Title"] = "Financial";
        var client = await LoadClientAsync(id, c => c.Financial, c => c.Budgets);
        if (client is null) return NotFound();

        await PopulateWizardAsync(id);

        var f = client.Financial;
        var model = new FinancialStepModel
        {
            ClientId = id,
            GrossMonthlyIncome = f?.GrossMonthlyIncome,
            NetMonthlyIncome = f?.NetMonthlyIncome,
            OtherIncome = f?.OtherIncome,
            OtherIncomeSource = f?.OtherIncomeSource,
            Budget = BudgetLinesFor(client.Budgets, f),
            BankName = f?.BankName,
            YearsAtBank = f?.YearsAtBank
        };
        model.NetOfNet = NetOfNetFor(model);

        return View(model);
    }

    /// <summary>
    /// Saves the step, or - for <paramref name="command"/> "add" (the line chosen in
    /// <paramref name="addLine"/>), "remove:{index}" or "recalculate" - redraws the form
    /// with the change and a fresh NET of NET, saving nothing. Round-tripping keeps the Regulation 23A calculation in one place, on the
    /// server, rather than duplicated in script.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Financial(
        FinancialStepModel model, string? command, string? addLine)
    {
        ViewData["Title"] = "Financial";
        var client = await LoadClientAsync(model.ClientId, c => c.Financial, c => c.Budgets);
        if (client is null) return NotFound();

        NormaliseBudget(model);

        if (!string.IsNullOrEmpty(command) && command != "save")
        {
            if (command == "add" && addLine == BudgetCategories.Custom)
            {
                model.Budget.Add(new BudgetLineModel
                {
                    Category = BudgetCategories.Custom,
                    Kind = BudgetLineKind.Expense
                });
            }
            else if (command == "add" && BudgetCategories.Find(addLine) is not null)
            {
                model.Budget.First(l => l.Category == addLine).Shown = true;
            }
            else if (command.StartsWith("remove:", StringComparison.Ordinal) &&
                     int.TryParse(command["remove:".Length..], out var index) &&
                     index >= 0 && index < model.Budget.Count)
            {
                var line = model.Budget[index];

                if (line.IsCustom)
                {
                    model.Budget.RemoveAt(index);
                }
                else if (!line.IsMain)
                {
                    // Standard lines always exist; removing one clears it back into the list.
                    line.Amount = null;
                    line.Note = null;
                    line.Shown = false;
                }
            }

            // Posted values would otherwise win over the model, and after a removal every
            // row below it would show its neighbour's figures. Validation waits for Save.
            ModelState.Clear();
            model.NetOfNet = NetOfNetFor(model);
            await PopulateWizardAsync(model.ClientId);
            return View(model);
        }

        if (model.NetMonthlyIncome > model.GrossMonthlyIncome)
            ModelState.AddModelError(nameof(model.NetMonthlyIncome),
                "Net income cannot exceed gross income.");

        for (var i = 0; i < model.Budget.Count; i++)
        {
            var line = model.Budget[i];
            if (line.IsCustom && line.Amount > 0 && string.IsNullOrWhiteSpace(line.Description))
                ModelState.AddModelError($"{nameof(model.Budget)}[{i}].{nameof(line.Description)}",
                    "Say what this expense is.");
        }

        if (!ModelState.IsValid)
        {
            model.NetOfNet = NetOfNetFor(model);
            await PopulateWizardAsync(model.ClientId);
            return View(model);
        }

        var f = GetOrCreate(client.Financial, _db.ClientFinancials,
            () => new ClientFinancial { ClientId = client.Id });
        client.Financial = f;

        f.GrossMonthlyIncome = model.GrossMonthlyIncome;
        f.NetMonthlyIncome = model.NetMonthlyIncome;
        f.OtherIncome = model.OtherIncome;
        f.OtherIncomeSource = model.OtherIncomeSource;
        f.BankName = model.BankName;
        f.YearsAtBank = model.YearsAtBank;

        SaveBudget(client, model.Budget);

        // The totals the loan affordability assessment reads. Derived, never typed.
        f.TotalMonthlyExpenses = model.TotalExpenses;
        f.TotalMonthlyDebtRepayments = model.TotalDebtInstalments;

        client.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Financial details and budget saved.";
        return RedirectToAction(nameof(Banking), new { id = client.Id });
    }

    /// <summary>
    /// The budget as the form shows it: one line per standard category, then custom lines.
    /// <para>
    /// A client captured before the budget existed has only the two totals. They are
    /// carried into Other and Loans, so the first save does not quietly zero them.
    /// </para>
    /// </summary>
    private static List<BudgetLineModel> BudgetLinesFor(
        IEnumerable<ClientBudget> saved, ClientFinancial? financial)
    {
        var rows = saved.ToList();
        var carryOver = rows.Count == 0;

        var lines = BudgetCategories.Standard.Select(c =>
        {
            var row = rows.FirstOrDefault(r => r.Category == c.Key);
            var line = new BudgetLineModel
            {
                Id = row?.Id,
                Category = c.Key,
                Kind = c.Kind,
                Description = c.Label,
                Amount = row?.Amount,
                Note = row?.Notes,
                Hint = c.Hint,
                Group = c.Group
            };

            if (carryOver && financial is not null)
            {
                var earlier = c.Key switch
                {
                    "Other" => financial.TotalMonthlyExpenses,
                    "Loans" => financial.TotalMonthlyDebtRepayments,
                    _ => null
                };

                if (earlier > 0)
                {
                    line.Amount = earlier;
                    line.Note = "Carried over from the total captured before the budget.";
                }
            }

            return line;
        }).ToList();

        lines.AddRange(rows
            .Where(r => BudgetCategories.Find(r.Category) is null)
            .OrderBy(r => r.DisplayOrder)
            .Select(r => new BudgetLineModel
            {
                Id = r.Id,
                Category = BudgetCategories.Custom,
                Kind = BudgetLineKind.Expense,
                Description = r.Description,
                Amount = r.Amount,
                Note = r.Notes
            }));

        return lines;
    }

    /// <summary>
    /// Rebuilds the posted budget from the catalogue. The form carries each line's category
    /// and figures; the kind and label come from here, so a tampered post cannot move an
    /// expense into debt or rename a standard line.
    /// </summary>
    private static void NormaliseBudget(FinancialStepModel model)
    {
        var posted = model.Budget ?? new List<BudgetLineModel>();

        var standard = BudgetCategories.Standard.Select(c =>
        {
            var line = posted.FirstOrDefault(l => l.Category == c.Key) ?? new BudgetLineModel();
            line.Category = c.Key;
            line.Kind = c.Kind;
            line.Description = c.Label;
            line.Hint = c.Hint;
            line.Group = c.Group;
            return line;
        });

        var custom = posted
            .Where(l => BudgetCategories.Find(l.Category) is null)
            .Select(l =>
            {
                l.Category = BudgetCategories.Custom;
                l.Kind = BudgetLineKind.Expense;
                l.Description = l.Description?.Trim();
                return l;
            });

        model.Budget = standard.Concat(custom).ToList();
    }

    /// <summary>
    /// Writes the budget lines. Existing rows are matched only among this client's own
    /// budget - an id posted from another client's form matches nothing and is ignored.
    /// </summary>
    private void SaveBudget(Client client, List<BudgetLineModel> lines)
    {
        var existing = client.Budgets.ToList();
        var kept = new HashSet<Guid>();
        var today = DateTime.UtcNow.Date;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            // An added line left empty is a line nobody wanted.
            if (line.IsCustom && string.IsNullOrWhiteSpace(line.Description) && !(line.Amount > 0))
                continue;

            var row = existing.FirstOrDefault(r => line.Id is not null && r.Id == line.Id)
                      ?? (line.IsCustom ? null : existing.FirstOrDefault(r => r.Category == line.Category));

            if (row is null)
            {
                // Through the DbSet, not client.Budgets - see GetOrCreate.
                row = new ClientBudget { ClientId = client.Id };
                _db.ClientBudgets.Add(row);
            }

            row.Kind = line.Kind;
            row.Category = line.Category;
            row.Description = line.Description ?? "";
            row.Amount = line.Amount ?? 0m;
            row.Notes = string.IsNullOrWhiteSpace(line.Note) ? null : line.Note.Trim();
            row.DisplayOrder = i;
            row.BudgetDate = today;

            kept.Add(row.Id);
        }

        _db.ClientBudgets.RemoveRange(existing.Where(r => !kept.Contains(r.Id)));
    }

    /// <summary>
    /// NET of NET for the figures on the form: the affordability assessment with a nil
    /// instalment. Null until gross and net pay are captured.
    /// </summary>
    private NetOfNetView? NetOfNetFor(FinancialStepModel model) =>
        NetOfNetFor(model.GrossMonthlyIncome, model.NetMonthlyIncome, model.OtherIncome,
            model.TotalExpenses, model.TotalDebtInstalments);

    private NetOfNetView? NetOfNetFor(
        decimal? gross, decimal? net, decimal? other, decimal expenses, decimal debt)
    {
        if (!(gross > 0) || !(net > 0)) return null;

        var input = new AffordabilityInput(
            GrossMonthlyIncome: gross ?? 0m,
            NetMonthlyIncome: net ?? 0m,
            DeclaredMonthlyExpenses: expenses,
            ExistingDebtRepayments: debt,
            ProposedInstalment: 0m,
            OtherMonthlyIncome: other ?? 0m);

        var result = _affordability.Assess(input);

        return new NetOfNetView
        {
            NetIncome = input.NetMonthlyIncome,
            OtherIncome = input.OtherMonthlyIncome,
            DeclaredExpenses = expenses,
            StatutoryMinimumExpenses = result.StatutoryMinimumExpenses,
            AppliedExpenses = result.AppliedExpenses,
            DebtInstalments = debt,
            NetOfNet = result.DiscretionaryIncome
        };
    }

    // ------------------------------------------------------------- step 4

    [HttpGet]
    public async Task<IActionResult> Banking(Guid id)
    {
        ViewData["Title"] = "Banking";
        var client = await LoadClientAsync(id, c => c.BankAccounts, c => c.Wallets);
        if (client is null) return NotFound();

        await PopulateWizardAsync(id);
        await PopulateBanksAsync();

        ViewBag.Client = client;
        return View(new BankAccountModel
        {
            ClientId = id,
            AccountHolderName = $"{client.FirstName} {client.Surname}".Trim(),
            IsPrimary = client.BankAccounts.Count == 0
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddBankAccount(BankAccountModel model)
    {
        ViewData["Title"] = "Banking";
        var client = await LoadClientAsync(model.ClientId, c => c.BankAccounts, c => c.Wallets);
        if (client is null) return NotFound();

        // Cheap pre-flight. A malformed account number rejected here costs nothing; the same
        // number rejected inside a batch costs a failed collection and a load report to unpick.
        var format = await _validation.ValidateBankAccountAsync(
            model.AccountNumber, model.BranchCode, model.AccountType);

        if (!format.Success)
            ModelState.AddModelError(nameof(model.AccountNumber),
                format.Message ?? "The bank account details failed validation.");

        if (!ModelState.IsValid)
        {
            await PopulateWizardAsync(model.ClientId);
            await PopulateBanksAsync();
            ViewBag.Client = client;
            return View("Banking", model);
        }

        if (model.IsPrimary)
            foreach (var existing in client.BankAccounts) existing.IsPrimary = false;

        // Added through the DbSet, not through client.BankAccounts - see GetOrCreate below.
        _db.ClientBankAccounts.Add(new ClientBankAccount
        {
            ClientId = client.Id,
            AccountHolderName = model.AccountHolderName.Trim(),
            BankName = model.BankName,
            BranchCode = model.BranchCode.Trim(),
            AccountNumber = model.AccountNumber.Trim(),
            AccountType = model.AccountType,
            IsPrimary = model.IsPrimary || client.BankAccounts.Count == 0
        });

        client.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Bank account added.";
        return RedirectToAction(nameof(Banking), new { id = client.Id });
    }

    /// <summary>
    /// Runs account verification against the bank.
    /// <para>
    /// Separate from adding the account on purpose: AVS is a paid, rate-limited lookup, so it
    /// is an explicit operator action rather than something that fires on every keystroke.
    /// </para>
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> VerifyAccount(Guid id, Guid accountId)
    {
        var client = await LoadClientAsync(id, c => c.BankAccounts);
        if (client is null) return NotFound();

        var account = client.BankAccounts.FirstOrDefault(a => a.Id == accountId);
        if (account is null) return NotFound();

        var result = await _validation.VerifyAccountAsync(
            serviceKey: string.Empty, // resolved inside the live client from the tenant key
            new AvsRequest
            {
                AccountReference = AMPay.Domain.Portal.NetcashReference.Clean(client.ClientNumber),
                AccountNumber = account.AccountNumber,
                BranchCode = account.BranchCode,
                AccountType = account.AccountType,
                IdNumber = client.IsSaIdNumber ? client.IdNumber : null,
                Initials = client.FirstName.Length > 0 ? client.FirstName[..1] : null,
                Surname = client.Surname,
                AccountHolderName = string.IsNullOrWhiteSpace(account.AccountHolderName) ? $"{client.FirstName} {client.Surname}" : account.AccountHolderName
            });

        if (result.Success && result.Data is not null)
        {
            account.AvsVerified = result.Data.AccountExists == true;
            account.AvsVerifiedUtc = DateTime.UtcNow;
            account.AvsResultJson = System.Text.Json.JsonSerializer.Serialize(result.Data);

            await _db.SaveChangesAsync();

            var avs = result.Data;
            if (avs.AnswerPending)
            {
                TempData["Info"] = $"The bank could not answer straight away; Netcash will have the result later (reference {avs.Reference}).";
            }
            else
            {
                // Say which checks failed, not just that something did.
                var misses = new List<string>();
                if (avs.AccountExists == false) misses.Add("the account number is not valid at the bank");
                if (avs.AccountActive == false) misses.Add("the account is not active");
                if (avs.IdNumberMatches == false) misses.Add("the ID number does not match the account holder");
                if (avs.SurnameMatches == false) misses.Add("the surname does not match");
                if (avs.InitialsMatch == false) misses.Add("the initials do not match");
                if (avs.AccountAcceptsDebits == false) misses.Add("the account does not accept debit orders");

                TempData[account.AvsVerified && misses.Count == 0 ? "Success" : "Error"] = account.AvsVerified && misses.Count == 0
                    ? "Account verified against the bank: it exists, matches the client and accepts debit orders."
                    : misses.Count > 0
                        ? "The bank's answer: " + string.Join("; ", misses) + "."
                        : "The bank did not confirm this account.";
            }
        }
        else
        {
            TempData["Error"] = result.Message ?? "Account verification failed.";
        }

        return RedirectToAction(nameof(Banking), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveBankAccount(Guid id, Guid accountId)
    {
        var client = await LoadClientAsync(id, c => c.BankAccounts);
        if (client is null) return NotFound();

        var account = client.BankAccounts.FirstOrDefault(a => a.Id == accountId);
        if (account is null) return NotFound();

        // An account backing a live mandate must not disappear underneath it.
        var inUse = await _db.Mandates.AnyAsync(m =>
            m.BankAccountId == accountId && m.Status != MandateStatus.Cancelled);

        if (inUse)
        {
            TempData["Error"] =
                "This account backs a DebiCheck mandate that is not cancelled. Cancel the mandate first.";
            return RedirectToAction(nameof(Banking), new { id });
        }

        _db.ClientBankAccounts.Remove(account);
        await _db.SaveChangesAsync();

        TempData["Success"] = "Bank account removed.";
        return RedirectToAction(nameof(Banking), new { id });
    }

    // ------------------------------------------------------------- repayment terms

    /// <summary>
    /// Repayment terms used to be captured here, as step 5. They now belong to a loan,
    /// raised once the client is onboarded - see LoansController. Kept as a redirect so an
    /// old link or bookmark lands somewhere useful instead of a 404.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Payback(Guid id)
    {
        var client = await LoadClientAsync(id);
        if (client is null) return NotFound();

        if (ClientStatusInfo.CanBorrow(client.Status))
            return RedirectToAction("Create", "Loans", new { clientId = id });

        TempData["Info"] =
            "Repayment terms are now set when a loan is raised, after onboarding is complete " +
            "and the client's identity document and payslip have been accepted.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // ------------------------------------------------------------- step 6

    [HttpGet]
    public async Task<IActionResult> Address(Guid id)
    {
        ViewData["Title"] = "Address";
        var client = await LoadClientAsync(id, c => c.Addresses);
        if (client is null) return NotFound();

        await PopulateWizardAsync(id);

        var a = client.Addresses.FirstOrDefault(x => x.AddressType == AddressType.Physical);
        return View(new AddressStepModel
        {
            ClientId = id,
            Id = a?.Id,
            AddressType = AddressType.Physical,
            Line1 = a?.Line1,
            Line2 = a?.Line2,
            Suburb = a?.Suburb,
            City = a?.City,
            Province = a?.Province,
            PostalCode = a?.PostalCode,
            HomeTelephone = a?.HomeTelephone,
            MobileNumber = a?.MobileNumber,
            EmailAddress = a?.EmailAddress
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Address(AddressStepModel model)
    {
        ViewData["Title"] = "Address";
        var client = await LoadClientAsync(model.ClientId, c => c.Addresses);
        if (client is null) return NotFound();

        // DebiCheck contacts the debtor on this number, so it is not optional here even
        // though the column allows null.
        if (string.IsNullOrWhiteSpace(model.MobileNumber))
            ModelState.AddModelError(nameof(model.MobileNumber),
                "A mobile number is required - DebiCheck uses it to reach the debtor.");

        if (!ModelState.IsValid)
        {
            await PopulateWizardAsync(model.ClientId);
            return View(model);
        }

        var a = client.Addresses.FirstOrDefault(x => x.AddressType == model.AddressType);
        if (a is null)
        {
            a = new ClientAddress { ClientId = client.Id, AddressType = model.AddressType };
            _db.ClientAddresses.Add(a);
        }

        a.Line1 = model.Line1;
        a.Line2 = model.Line2;
        a.Suburb = model.Suburb;
        a.City = model.City;
        a.Province = model.Province;
        a.PostalCode = model.PostalCode;
        a.HomeTelephone = model.HomeTelephone;
        a.MobileNumber = model.MobileNumber;
        a.EmailAddress = model.EmailAddress;

        client.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Address saved.";
        return RedirectToAction(nameof(OtherDetails), new { id = client.Id });
    }

    // ------------------------------------------------------------- step 7

    [HttpGet]
    public async Task<IActionResult> OtherDetails(Guid id)
    {
        ViewData["Title"] = "Other details";
        var client = await LoadClientAsync(id, c => c.OtherDetails);
        if (client is null) return NotFound();

        await PopulateWizardAsync(id);

        var o = client.OtherDetails;
        return View(new OtherDetailsStepModel
        {
            ClientId = id,
            RiskCategory = o?.RiskCategory,
            ClientCategory = o?.ClientCategory,
            Source = o?.Source,
            DataProcessingConsent = o?.DataProcessingConsent ?? false,
            CreditCheckConsent = o?.CreditCheckConsent ?? false,
            MarketingConsent = o?.MarketingConsent ?? false,
            Comments = o?.Comments
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OtherDetails(OtherDetailsStepModel model)
    {
        ViewData["Title"] = "Other details";
        var client = await LoadClientAsync(model.ClientId, c => c.OtherDetails);
        if (client is null) return NotFound();

        if (!model.DataProcessingConsent)
            ModelState.AddModelError(nameof(model.DataProcessingConsent),
                "POPIA consent is required before this client can be activated.");

        if (!ModelState.IsValid)
        {
            await PopulateWizardAsync(model.ClientId);
            return View(model);
        }

        var o = GetOrCreate(client.OtherDetails, _db.ClientOtherDetails,
            () => new ClientOtherDetails { ClientId = client.Id });
        client.OtherDetails = o;

        o.RiskCategory = model.RiskCategory;
        o.ClientCategory = model.ClientCategory;
        o.Source = model.Source;
        o.Comments = model.Comments;

        // Consent timestamps are the evidence, so only stamp them on the transition to true.
        if (model.DataProcessingConsent && !o.DataProcessingConsent)
            o.DataProcessingConsentUtc = DateTime.UtcNow;
        if (model.CreditCheckConsent && !o.CreditCheckConsent)
            o.CreditCheckConsentUtc = DateTime.UtcNow;
        if (model.MarketingConsent && !o.MarketingConsent)
            o.MarketingConsentUtc = DateTime.UtcNow;

        o.DataProcessingConsent = model.DataProcessingConsent;
        o.CreditCheckConsent = model.CreditCheckConsent;
        o.MarketingConsent = model.MarketingConsent;

        client.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Other details saved.";
        return RedirectToAction(nameof(References), new { id = client.Id });
    }

    // ------------------------------------------------------------- credit check

    [HttpGet]
    public async Task<IActionResult> CreditCheck(Guid id)
    {
        var client = await LoadClientAsync(id, c => c.CreditEnquiries);
        if (client is null) return NotFound();

        // An enquiry still waiting gets one look each time the page opens - cheap, and the
        // operator sees the report as soon as the bureau has answered.
        foreach (var pending in client.CreditEnquiries.Where(e => e.Status == CreditEnquiryStatus.Submitted && e.EnquiryReference is not null))
            await CollectReportAsync(client, pending);

        ViewData["Title"] = "Credit check";
        ViewBag.Screening = await _screening.EvaluateAsync(id, ScreeningTrigger.DetailsChanged, User.Identity?.Name);
        await PopulateWizardAsync(id, OnboardingStep.CreditCheck);
        ViewBag.Client = client;
        return View(client.CreditEnquiries.OrderByDescending(e => e.EnquiryDate).ToList());
    }

    /// <summary>
    /// Sends a credit bureau enquiry through Netcash risk reports. Refused without the operator
    /// recording the client's consent (NCA s81, POPIA): an enquiry marks the client's credit record.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreditCheck(Guid id, CreditBureau bureau, int reasonCode, bool consent)
    {
        var client = await LoadClientAsync(id, c => c.CreditEnquiries);
        if (client is null) return NotFound();
        await _db.Entry(client).Collection(c => c.Addresses).LoadAsync();

        // Good to go is information for the lender, not a gate: the credit check may run whatever it says.
        await _screening.EvaluateAsync(id, ScreeningTrigger.DetailsChanged, User.Identity?.Name);

        if (!consent)
        {
            TempData["Error"] = "Record that the client consented to this credit check before sending it.";
            return RedirectToAction(nameof(CreditCheck), new { id });
        }
        if (!client.IsSaIdNumber || !AMPay.Domain.Validation.SaIdNumber.IsValid(client.IdNumber))
        {
            TempData["Error"] = "A credit check needs a valid South African ID number on the client's file.";
            return RedirectToAction(nameof(CreditCheck), new { id });
        }
        if (!CreditCheckReasons.ForLending.Any(r => r.Code == reasonCode))
            reasonCode = CreditCheckReasons.CreditApplication;

        var result = await _bureau.SubmitAsync(new CreditCheckRequest(
            client.ClientNumber, client.IdNumber, client.Surname, client.FirstName, bureau, reasonCode, SubjectOf(client)));

        var enquiry = new ClientCreditEnquiry
        {
            ClientId = client.Id,
            Bureau = bureau.ToString(),
            ReasonCode = reasonCode,
            ConsentRecordedUtc = DateTime.UtcNow,
            RequestedByUserId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
            EnquiryReference = result.Success ? result.Data : null,
            Status = result.Success ? CreditEnquiryStatus.Submitted : CreditEnquiryStatus.Failed,
            Outcome = result.Success ? "Waiting for the bureau" : result.Message
        };
        _db.ClientCreditEnquiries.Add(enquiry);
        await _db.SaveChangesAsync();

        if (result.Success)
        {
            await CollectReportAsync(client, enquiry); // some bureaus answer at once
            TempData[enquiry.Status == CreditEnquiryStatus.ReportReceived ? "Success" : "Info"] =
                enquiry.Status == CreditEnquiryStatus.ReportReceived
                    ? "The credit report is in."
                    : "Credit check sent. The report usually takes a minute - this page checks for it each time it opens.";
        }
        else
        {
            TempData["Error"] = result.Message ?? "The credit check could not be sent.";
        }
        return RedirectToAction(nameof(CreditCheck), new { id });
    }

    /// <summary>Opens a received credit report (PDF), for staff of the client's business only.</summary>
    [HttpGet]
    public async Task<IActionResult> CreditReport(Guid id, Guid enquiryId)
    {
        var client = await LoadClientAsync(id, c => c.CreditEnquiries);
        var enquiry = client?.CreditEnquiries.FirstOrDefault(e => e.Id == enquiryId);
        if (enquiry?.ReportPointer is null) return NotFound();

        var stream = await _store.OpenAsync(enquiry.ReportPointer);
        if (stream is null) return NotFound();

        Response.Headers.CacheControl = "no-store";
        return File(stream, "application/pdf");
    }

    /// <summary>The client's details a direct bureau enquiry (Experian) needs: gender, birth date, physical address, cell.</summary>
    public static CreditCheckSubject SubjectOf(Client client)
    {
        var home = client.Addresses.FirstOrDefault(a => a.AddressType == AddressType.Physical) ?? client.Addresses.FirstOrDefault();
        var gender = client.Gender?.Trim().ToUpperInvariant() switch
        {
            "MALE" or "M" => 'M',
            "FEMALE" or "F" => 'F',
            _ => AMPay.Domain.Validation.SaIdNumber.IsValid(client.IdNumber) && client.IdNumber.Length == 13
                ? (client.IdNumber[6] >= '5' ? 'M' : 'F') : (char?)null
        };
        var place = new[] { home?.Suburb, home?.City }.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        return new CreditCheckSubject(
            gender,
            client.DateOfBirth,
            client.MiddleNames,
            home?.Line1,
            !string.IsNullOrWhiteSpace(home?.Line2) ? home!.Line2 : place.FirstOrDefault(),
            !string.IsNullOrWhiteSpace(home?.Line2) ? place.FirstOrDefault() : place.Skip(1).FirstOrDefault(),
            home?.Province,
            home?.PostalCode,
            client.Addresses.Select(a => a.MobileNumber).FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)));
    }

    /// <summary>Asks Netcash for the report once; stores it when it is in.</summary>
    private async Task CollectReportAsync(Client client, ClientCreditEnquiry enquiry)
    {
        var report = await _bureau.FetchReportAsync(enquiry.EnquiryReference!);
        if (!report.Success)
        {
            enquiry.Status = CreditEnquiryStatus.Failed;
            enquiry.Outcome = report.Message;
        }
        else if (report.Data is { Length: > 0 } pdf)
        {
            var stored = await _store.SaveAsync(client.TenantId, client.Id, $"credit-report-{enquiry.Bureau}.pdf", new MemoryStream(pdf));
            enquiry.ReportPointer = stored.StoragePath;
            enquiry.Score ??= _bureau.ScoreFor(enquiry.EnquiryReference!);
            enquiry.ReportReceivedUtc = DateTime.UtcNow;
            enquiry.Status = CreditEnquiryStatus.ReportReceived;
            enquiry.Outcome = enquiry.Score is { } score ? $"Report received. Compuscore {score}." : "Report received";
        }
        else
        {
            return; // not ready yet
        }
        await _db.SaveChangesAsync();
    }

    // ------------------------------------------------------------- photograph

    /// <summary>Largest photo accepted. A phone camera shot is resized in the browser well below this.</summary>
    public const int MaxPhotoBytes = 5 * 1024 * 1024;

    [HttpGet]
    public async Task<IActionResult> Photo(Guid id)
    {
        var client = await LoadClientAsync(id, c => c.Photo);
        if (client is null) return NotFound();

        ViewData["Title"] = "Photograph";
        await PopulateWizardAsync(id, OnboardingStep.Photo);
        ViewBag.Client = client;
        return View();
    }

    /// <summary>
    /// Saves the client's photograph, from the camera (a data URL the page captured) or an
    /// uploaded file. The bytes decide what it is; anything that is not a JPEG, PNG or WebP image
    /// is refused. It is stored privately, like the identity documents.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(MaxPhotoBytes * 2)]
    public async Task<IActionResult> Photo(Guid id, IFormFile? file, string? captured)
    {
        var client = await LoadClientAsync(id, c => c.Photo);
        if (client is null) return NotFound();

        var (bytes, contentType, error) = await ReadPhotoAsync(file, captured);
        if (bytes is null)
        {
            TempData["Error"] = error ?? PhotoHelp;
            return RedirectToAction(nameof(Photo), new { id });
        }

        await StorePhotoAsync(client, bytes, contentType!);

        TempData["Success"] = "Photograph saved.";
        return RedirectToAction(nameof(Summary), new { id });
    }

    private const string PhotoHelp = "Take a photo with the camera, or upload a JPG, PNG or WebP picture of 5 MB or less.";

    /// <summary>
    /// The picture from the camera (a data URL the page captured) or the upload. All null when
    /// neither was given; an error when what was given is not a usable picture.
    /// </summary>
    private static async Task<(byte[]? Bytes, string? ContentType, string? Error)> ReadPhotoAsync(IFormFile? file, string? captured)
    {
        byte[] bytes;
        if (!string.IsNullOrWhiteSpace(captured))
        {
            var comma = captured.IndexOf(',');
            try { bytes = Convert.FromBase64String(comma >= 0 ? captured[(comma + 1)..] : captured); }
            catch (FormatException) { return (null, null, PhotoHelp); }
        }
        else if (file is { Length: > 0 })
        {
            if (file.Length > MaxPhotoBytes)
                return (null, null, "That photo is over 5 MB. Use a smaller one or take it with the camera.");
            await using var s = file.OpenReadStream();
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            bytes = ms.ToArray();
        }
        else
        {
            return (null, null, null);
        }

        var contentType = bytes is { Length: > 0 and <= MaxPhotoBytes } ? TenantLogo.SniffContentType(bytes) : null;
        return contentType is null ? (null, null, PhotoHelp) : (bytes, contentType, null);
    }

    private async Task StorePhotoAsync(Client client, byte[] bytes, string contentType)
    {
        var extension = contentType switch { "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" };
        var stored = await _store.SaveAsync(client.TenantId, client.Id, "photo" + extension, new MemoryStream(bytes));

        var photo = await _db.ClientPhotos.FirstOrDefaultAsync(p => p.ClientId == client.Id);
        var oldPath = photo?.StoragePath;
        if (photo is null)
        {
            photo = new ClientPhoto { ClientId = client.Id };
            _db.ClientPhotos.Add(photo);
        }
        photo.StoragePath = stored.StoragePath;
        photo.ContentType = contentType;
        photo.CapturedUtc = DateTime.UtcNow;
        photo.CapturedByUserId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        client.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        if (oldPath is not null && oldPath != stored.StoragePath) await _store.DeleteAsync(oldPath);
    }

    /// <summary>The client's photo, for signed-in staff of that business only; never cached by the browser.</summary>
    [HttpGet]
    public async Task<IActionResult> PhotoImage(Guid id)
    {
        var client = await LoadClientAsync(id, c => c.Photo);
        if (client?.Photo is null) return NotFound();

        var stream = await _store.OpenAsync(client.Photo.StoragePath);
        if (stream is null) return NotFound();

        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(stream, client.Photo.ContentType ?? "image/jpeg");
    }

    // ------------------------------------------------------------- summary step

    /// <summary>
    /// The last step: everything captured on one page, what is still missing, and the button that
    /// onboards the client once nothing required is.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Summary(Guid id)
    {
        var client = await _db.Clients
            .Include(c => c.Employment)
            .Include(c => c.Financial)
            .Include(c => c.BankAccounts)
            .Include(c => c.Addresses)
            .Include(c => c.OtherDetails)
            .Include(c => c.References)
            .Include(c => c.Documents)
            .Include(c => c.Photo)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (client is null) return NotFound();

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(client.TenantId);

        ViewData["Title"] = "Summary";
        await PopulateWizardAsync(id, OnboardingStep.Summary);

        // What Activate will insist on, worked out the same way, so the page never promises more.
        var missing = new List<string>();
        if (client.BankAccounts.Count == 0) missing.Add("a bank account");
        if (!client.Addresses.Any(a => !string.IsNullOrWhiteSpace(a.MobileNumber))) missing.Add("a mobile number");
        if (client.OtherDetails?.DataProcessingConsent != true) missing.Add("POPIA consent");
        foreach (var required in DocumentsController.Required)
            if (!client.Documents.Any(d => d.DocumentType == required && d.ReviewStatus == DocumentReviewStatus.Approved))
                missing.Add($"an accepted {DocumentsController.Describe(required).ToLowerInvariant()}");

        ViewBag.Missing = missing;
        ViewBag.Screening = await _screening.EvaluateAsync(id, ScreeningTrigger.DetailsChanged, User.Identity?.Name);
        var f = client.Financial;
        ViewBag.NetOfNet = f is null ? null
            : NetOfNetFor(f.GrossMonthlyIncome, f.NetMonthlyIncome, f.OtherIncome,
                f.TotalMonthlyExpenses ?? 0m, f.TotalMonthlyDebtRepayments ?? 0m);
        return View(client);
    }

    // ------------------------------------------------------- remaining tabs

    /// <summary>
    /// Steps 8 to 13: References, Budgets, Credit check, Notes, Documents, Photograph.
    /// <para>
    /// Budgets is captured on the Financial step, beside the income it is set against, and
    /// this sends it there.
    /// </para>
    /// <para>
    /// GAP - not yet built. References and Notes are plain CRUD over entities that
    /// already exist. Credit check needs a bureau decision (see ICreditBureauClient), and
    /// Documents and Photograph need Azure Blob Storage wired up. None of them block a
    /// DebiCheck mandate, which is why they are last.
    /// </para>
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Step(Guid id, OnboardingStep step)
    {
        var client = await LoadClientAsync(id);
        if (client is null) return NotFound();

        if (step == OnboardingStep.Budgets)
            return RedirectToAction(nameof(Financial), "Clients", new { id }, "budget");

        await PopulateWizardAsync(id, step);

        ViewData["Title"] = OnboardingSteps.All.First(s => s.Step == step).Label;
        ViewBag.Step = step;
        ViewBag.ClientId = id;
        return View("PendingStep");
    }

    // ------------------------------------------------------------- summary

    [HttpGet]
    public async Task<IActionResult> Details(Guid id)
    {
        ViewData["Title"] = "Client";

        var client = await _db.Clients
            .Include(c => c.Employment)
            .Include(c => c.Financial)
            .Include(c => c.Documents)
            .Include(c => c.Loans).ThenInclude(l => l.CreditPackage)
            .Include(c => c.OtherDetails)
            .Include(c => c.BankAccounts)
            .Include(c => c.Addresses)
            .Include(c => c.Mandates)
            .Include(c => c.Photo)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (client is null) return NotFound();

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(client.TenantId);

        var f = client.Financial;
        ViewBag.NetOfNet = f is null ? null
            : NetOfNetFor(f.GrossMonthlyIncome, f.NetMonthlyIncome, f.OtherIncome,
                f.TotalMonthlyExpenses ?? 0m, f.TotalMonthlyDebtRepayments ?? 0m);

        ViewBag.Screening = await _screening.EvaluateAsync(id, ScreeningTrigger.DetailsChanged, User.Identity?.Name);
        ViewBag.RecentNotes = await _db.ClientNotes.AsNoTracking()
            .Where(n => n.ClientId == id).OrderByDescending(n => n.CreatedUtc).Take(4).ToListAsync();

        var publisher = HttpContext.RequestServices.GetRequiredService<AMPay.Web.Services.ClientPortalPublisher>();
        ViewBag.PortalConfigured = publisher.IsConfigured;
        ViewBag.MandateGates = await AMPay.Web.Services.MandateGate.WaitingAsync(_db, client.Id);
        ViewBag.PortalLink = AccountLinkFor(publisher, client.TenantId);

        await PopulateWizardAsync(id);
        return View(client);
    }

    /// <summary>Moves a draft client to active once the mandate-critical steps are present.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Activate(Guid id)
    {
        var client = await LoadClientAsync(id,
            c => c.BankAccounts, c => c.Addresses, c => c.OtherDetails, c => c.Documents);

        if (client is null) return NotFound();

        var missing = new List<string>();

        if (client.BankAccounts.Count == 0) missing.Add("a bank account");
        if (!client.Addresses.Any(a => !string.IsNullOrWhiteSpace(a.MobileNumber)))
            missing.Add("a mobile number");
        if (client.OtherDetails?.DataProcessingConsent != true) missing.Add("POPIA consent");

        // Verified documents, not merely uploaded ones. This is the control that lets a
        // client captured through a public self-service link be trusted at all.
        foreach (var required in DocumentsController.Required)
        {
            var accepted = client.Documents.Any(d =>
                d.DocumentType == required && d.ReviewStatus == DocumentReviewStatus.Approved);

            if (!accepted)
                missing.Add($"an accepted {DocumentsController.Describe(required).ToLowerInvariant()}");
        }

        if (missing.Count > 0)
        {
            TempData["Error"] =
                $"This client cannot be onboarded without {string.Join(", ", missing)}.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // Onboarded, not Active. Active means the client is holding a disbursed loan, and
        // that is set by the loan, not here. Conflating the two makes it impossible to say
        // how much of the book is actually lending.
        client.Status = ClientStatus.Onboarded;
        client.UpdatedUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        _log.LogInformation("Client {ClientNumber} onboarded.", client.ClientNumber);

        TempData["Success"] =
            "Client onboarded. A DebiCheck mandate can now be originated and credit advanced.";
        return RedirectToAction(nameof(Details), new { id });
    }

    // ------------------------------------------------------------- helpers

    /// <summary>
    /// Returns the existing child, or creates one and registers it on the DbSet.
    /// <para>
    /// The DbSet.Add matters. Every entity here initialises its own key with
    /// <c>Guid.NewGuid()</c>, so when a new child is attached through a tracked parent's
    /// navigation property, EF sees a key that is already set, concludes the row must
    /// already exist, and marks the entity Modified. SaveChanges then issues an UPDATE
    /// against a row that was never inserted and throws DbUpdateConcurrencyException
    /// ("expected to affect 1 row(s), but actually affected 0").
    /// </para>
    /// <para>
    /// Adding through the DbSet states the intent explicitly and always produces an INSERT.
    /// </para>
    /// </summary>
    private static T GetOrCreate<T>(T? existing, DbSet<T> set, Func<T> create) where T : class
    {
        if (existing is not null) return existing;

        var created = create();
        set.Add(created);
        return created;
    }

    /// <summary>The client asked not to get birthday and milestone messages (or asked for them again).</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.TenantAdministration)]
    public async Task<IActionResult> MilestoneMessages(Guid id, bool off)
    {
        var client = await LoadClientAsync(id);
        if (client is null) return NotFound();
        client.MilestoneMessagesOff = off;
        if (off)
        {
            var milestone = AMPay.Domain.Messaging.MessageTemplateDefaults.Milestone.ToList();
            foreach (var m in await _db.ClientMessages.Where(m => m.ClientId == id && milestone.Contains(m.Code) &&
                         (m.Status == ClientMessageStatus.Scheduled || m.Status == ClientMessageStatus.Held)).ToListAsync())
            {
                m.Status = ClientMessageStatus.Cancelled;
                m.Note = "Cancelled: the client turned off birthday and milestone messages.";
            }
        }
        await _db.SaveChangesAsync();
        TempData["Success"] = off ? "Birthday and milestone messages turned off for this client." : "Birthday and milestone messages turned on.";
        return RedirectToAction(nameof(Details), new { id });
    }

    /// <summary>
    /// Records a death: every message and all collection stop for good, each loan being collected
    /// is paused, and the letter to the executor (L11) is prepared for a person to check.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPolicies.TenantAdministration)]
    public async Task<IActionResult> RecordDeath(Guid id, DateTime? deceasedOn, string? executorName, string? executorEmail, string? executorAddress)
    {
        var client = await LoadClientAsync(id);
        if (client is null) return NotFound();
        var today = AMPay.Domain.Reporting.Sast.DateOf(DateTime.UtcNow);
        if (deceasedOn is null || deceasedOn.Value.Date > today)
        {
            TempData["Error"] = "Enter the date of death (not in the future).";
            return RedirectToAction(nameof(Details), new { id });
        }
        static string? Clean(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim()[..Math.Min(s.Trim().Length, max)];
        client.DeceasedOn = deceasedOn.Value.Date;
        client.ExecutorName = Clean(executorName, 200);
        client.ExecutorEmail = Clean(executorEmail, 254);
        client.ExecutorAddress = Clean(executorAddress, 300);

        foreach (var m in await _db.ClientMessages.Where(m => m.ClientId == id &&
                     (m.Status == ClientMessageStatus.Scheduled || m.Status == ClientMessageStatus.Held ||
                      m.Status == ClientMessageStatus.ToPost || m.Status == ClientMessageStatus.WaitingForProvider)).ToListAsync())
        {
            m.Status = ClientMessageStatus.Cancelled;
            m.Note = "Cancelled: the client has died.";
        }

        var loans = await _db.Loans.Where(l => l.ClientId == id && l.Status == LoanStatus.Disbursed).ToListAsync();
        foreach (var l in loans)
        {
            l.CollectionHold = CollectionHold.Deceased;
            l.CollectionHoldNote = "Client died " + client.DeceasedOn.Value.ToString("d MMM yyyy") + ". Refer to a person; credit life claim.";
            l.CollectionHoldUtc = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync();

        var messages = HttpContext.RequestServices.GetRequiredService<ClientMessageService>();
        foreach (var l in loans)
            await messages.QueueAsync(client.Id, l.Id, "L11", $"L11:{l.Id}");
        await _db.SaveChangesAsync();

        TempData["Warning"] = loans.Count == 0
            ? "Recorded as deceased. All messages are stopped."
            : $"Recorded as deceased. Collection is paused on {loans.Count} loan(s) and the letter to the executor is waiting under Client messages for you to check.";
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<Client?> LoadClientAsync(

        Guid id, params System.Linq.Expressions.Expression<Func<Client, object?>>[] includes)
    {
        IQueryable<Client> query = _db.Clients;
        foreach (var include in includes) query = query.Include(include);

        var client = await query.FirstOrDefaultAsync(c => c.Id == id);
        if (client is null) return null;

        await _tenant.LoadAsync();
        _tenant.EnsureCanAccess(client.TenantId);

        return client;
    }

    private async Task ValidateIdentityAsync(GeneralStepModel model)
    {
        if (!model.IsSaIdNumber) return;

        var result = await _validation.ValidateIdNumberAsync(model.IdNumber);
        if (!result.Success)
            ModelState.AddModelError(nameof(model.IdNumber),
                result.Code is "1" or NetcashCodes.ParameterError
                    ? "That is not a valid South African ID number. Clear the checkbox if this is a passport."
                    // Netcash could not check it (down, key refused): say so, rather than blame the number.
                    : result.Message ?? "The ID number could not be checked just now.");
    }

    private async Task PopulateWizardAsync(Guid clientId, OnboardingStep? step = null)
    {
        if (await BuildWizardAsync(_db, _screening, clientId, step) is { } wizard) ViewBag.Wizard = wizard;
    }

    /// <summary>The onboarding side menu for one client: which steps are done. Shared with the Documents page.</summary>
    internal static async Task<WizardContext?> BuildWizardAsync(AppDbContext _db, ScreeningService _screening, Guid clientId, OnboardingStep? step = null)
    {
        var client = await _db.Clients
            .AsNoTracking()
            .Include(c => c.Employment)
            .Include(c => c.Financial)
            .Include(c => c.OtherDetails)
            .Include(c => c.BankAccounts)
            .Include(c => c.Addresses)
            .Include(c => c.Documents)
            .FirstOrDefaultAsync(c => c.Id == clientId);

        if (client is null) return null;

        var done = new HashSet<OnboardingStep> { OnboardingStep.General };
        if (client.Employment is not null) done.Add(OnboardingStep.Employment);
        if (client.Financial is not null) done.Add(OnboardingStep.Financial);
        if (client.BankAccounts.Count > 0) done.Add(OnboardingStep.Banking);
        if (client.Addresses.Count > 0) done.Add(OnboardingStep.Address);
        if (client.OtherDetails is not null) done.Add(OnboardingStep.OtherDetails);
        var photoTaken = await _db.ClientPhotos.Where(p => p.ClientId == clientId).Select(p => (DateTime?)p.CapturedUtc).FirstOrDefaultAsync();
        if (photoTaken is not null) done.Add(OnboardingStep.Photo);
        if (await _db.ClientCreditEnquiries.AnyAsync(e => e.ClientId == clientId && e.Status == CreditEnquiryStatus.ReportReceived))
            done.Add(OnboardingStep.CreditCheck);
        if (await _db.ClientBudgets.AnyAsync(b => b.ClientId == clientId && b.Amount > 0 && b.Kind != BudgetLineKind.PayslipDeduction))
            done.Add(OnboardingStep.Budgets);
        if (await _db.ClientNotes.AnyAsync(n => n.ClientId == clientId)) done.Add(OnboardingStep.Notes);
        if (await _db.ClientReferences.AnyAsync(r => r.ClientId == clientId)) done.Add(OnboardingStep.References);
        if (await _screening.LatestAsync(clientId) is not null) done.Add(OnboardingStep.GoodToGo);

        // Documents count as done only once the required ones are actually accepted -
        // uploading a file is not the same as having it pass.
        if (DocumentsController.Required.All(t => client.Documents.Any(d =>
                d.DocumentType == t && d.ReviewStatus == DocumentReviewStatus.Approved)))
            done.Add(OnboardingStep.Documents);

        return new WizardContext
        {
            ClientId = client.Id,
            ClientNumber = client.ClientNumber,
            ClientName = $"{client.FirstName} {client.Surname}".Trim(),
            CurrentStep = step ?? OnboardingStep.General,
            CompletedSteps = done,
            Status = client.Status,
            PhotoTicks = photoTaken?.Ticks,
            CanRaiseLoan = ClientStatusInfo.CanBorrow(client.Status)
                && client.Documents.Any(d => d.DocumentType == DocumentType.IdDocument && d.ReviewStatus == DocumentReviewStatus.Approved)
                && client.Documents.Any(d => d.DocumentType == DocumentType.Payslip && d.ReviewStatus == DocumentReviewStatus.Approved)
        };
    }

    /// <summary>The lender's employer list for the Employment step's picker.</summary>
    private async Task PopulateEmployersAsync(Guid tenantId, Guid? selected)
    {
        ViewBag.Employers = await _db.Employers.AsNoTracking()
            .Where(e => e.TenantId == tenantId && (e.IsActive || e.Id == selected))
            .OrderBy(e => e.Name).ThenBy(e => e.PayPoint)
            .ToListAsync();

        // How many of the lender's clients work at each employer: shown when one is selected.
        ViewBag.EmployerClients = await _db.ClientEmployments.AsNoTracking()
            .Where(x => x.EmployerId != null && x.Client!.TenantId == tenantId)
            .GroupBy(x => x.EmployerId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count);
    }

    private async Task PopulateBanksAsync()
    {
        var banks = await _validation.GetDebiCheckParticipatingBanksAsync();
        ViewBag.Banks = banks.Data ?? new List<BankInfo>();
        ViewBag.BankListNote = banks.Success ? banks.Message : banks.Message ?? "The bank list could not be loaded.";
    }

    private Task<string> NextClientNumberAsync(Guid tenantId) => ClientNumbers.NextAsync(_db, tenantId);

    private IActionResult TenantNotSelected()
    {
        TempData["Info"] = "Select a customer account to work in.";
        return RedirectToAction("Index", "Tenants");
    }
}
