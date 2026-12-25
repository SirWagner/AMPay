using AMPay.Domain.Entities;
using AMPay.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AMPay.Web.Controllers;

/// <summary>Step 8: people who know the client - family, a friend, a colleague - to reach them through.</summary>
public partial class ClientsController
{
    public static readonly string[] ReferenceRelationships =
        { "Spouse or partner", "Parent", "Brother or sister", "Child", "Other family", "Friend", "Colleague", "Employer", "Neighbour", "Other" };

    [HttpGet]
    public async Task<IActionResult> References(Guid id)
    {
        var client = await LoadClientAsync(id);
        if (client is null) return NotFound();

        ViewData["Title"] = "References";
        await PopulateWizardAsync(id, OnboardingStep.References);

        return View(new ClientReferencesModel
        {
            ClientId = id,
            References = await _db.ClientReferences.AsNoTracking()
                .Where(r => r.ClientId == id).OrderBy(r => r.FullName).ToListAsync()
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddReference(Guid id, ReferenceInput input)
    {
        var client = await LoadClientAsync(id, c => c.Addresses);
        if (client is null) return NotFound();

        var mobile = Digits(input.MobileNumber);
        var phone = Digits(input.Telephone);
        string? problem =
            string.IsNullOrWhiteSpace(input.FullName) ? "Enter the reference's full name."
            : mobile is null && phone is null ? "Enter a cell or telephone number for the reference."
            : mobile is not null && mobile.Length != 10 ? "The cell number must have 10 digits, for example 082 123 4567."
            : phone is not null && phone.Length != 10 ? "The telephone number must have 10 digits, for example 011 123 4567."
            : Digits(client.Addresses.FirstOrDefault()?.MobileNumber) is { } own && own == mobile ? "That is the client's own cell number. A reference must be someone else."
            : null;

        if (problem is not null)
        {
            TempData["Error"] = problem;
            return RedirectToAction(nameof(References), new { id });
        }

        _db.ClientReferences.Add(new ClientReference
        {
            ClientId = id,
            FullName = Truncate(input.FullName!.Trim(), 200)!,
            Relationship = ReferenceRelationships.Contains(input.Relationship) ? input.Relationship : null,
            MobileNumber = mobile,
            Telephone = phone,
            EmailAddress = Truncate(input.EmailAddress?.Trim(), 200),
            AddressLine1 = Truncate(input.AddressLine1?.Trim(), 200),
            Suburb = Truncate(input.Suburb?.Trim(), 100),
            City = Truncate(input.City?.Trim(), 100),
            Comments = Truncate(input.Comments?.Trim(), 1000)
        });
        await _db.SaveChangesAsync();

        TempData["Success"] = $"Reference {input.FullName!.Trim()} added.";
        return RedirectToAction(nameof(References), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveReference(Guid id, Guid referenceId)
    {
        var client = await LoadClientAsync(id);
        if (client is null) return NotFound();

        var row = await _db.ClientReferences.FirstOrDefaultAsync(r => r.Id == referenceId && r.ClientId == id);
        if (row is not null)
        {
            _db.ClientReferences.Remove(row);
            await _db.SaveChangesAsync();
            TempData["Success"] = $"Reference {row.FullName} removed.";
        }

        return RedirectToAction(nameof(References), new { id });
    }

    private static string? Digits(string? s)
    {
        var d = new string((s ?? "").Where(char.IsDigit).ToArray());
        if (d.StartsWith("27") && d.Length == 11) d = "0" + d[2..];
        return d.Length == 0 ? null : d;
    }
}

public class ReferenceInput
{
    public string? FullName { get; set; }
    public string? Relationship { get; set; }
    public string? MobileNumber { get; set; }
    public string? Telephone { get; set; }
    public string? EmailAddress { get; set; }
    public string? AddressLine1 { get; set; }
    public string? Suburb { get; set; }
    public string? City { get; set; }
    public string? Comments { get; set; }
}

public class ClientReferencesModel
{
    public Guid ClientId { get; set; }
    public List<ClientReference> References { get; set; } = new();
}
