using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Pegasus.Core.Cases;
using Pegasus.Core.Identity;
using Pegasus.Core.WhatsApp;
using Pegasus.Web.Presentation;
using Pegasus.Web.WhatsApp;

namespace Pegasus.Web.Pages.Administration.Contacts;

[Authorize(Policy = StaffRoleNames.Administrator)]
public sealed class IndexModel(
    IContactDirectoryQueries contacts,
    IContactDirectoryAdministration administration,
    WhatsAppBridgeSettings whatsAppBridge,
    ReadWhatsAppChats readWhatsAppChats) : AdministrationPageModel
{
    public IReadOnlyList<ContactDirectoryRecord> Contacts { get; private set; } = [];
    /// <summary>The types whose list has a page after the one shown.</summary>
    public IReadOnlySet<ContactRole> TypesWithNextPage { get; private set; } = new HashSet<ContactRole>();
    /// <summary>How many WhatsApp chats are confirmed to each listed contact; null where WhatsApp is not configured.</summary>
    public IReadOnlyDictionary<Guid, int>? ConfirmedChats { get; private set; }
    public IReadOnlyList<ContactChoice> PossibleMatches { get; private set; } = [];
    /// <summary>Check existing contacts ran for a name, so no match is an answer.</summary>
    public bool MatchesChecked { get; private set; }
    public IReadOnlyList<PrincipalAdministrationDetails> PrincipalChoices { get; private set; } = [];

    [BindProperty(SupportsGet = true)] public ContactRole? Type { get; set; }
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    // PageModel.Page() takes the name Page.
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public ContactRole? CreateType { get; set; }

    [BindProperty] public Guid ContactId { get; set; }
    [BindProperty] public string OperationKey { get; set; } = NewOperationKey();
    [BindProperty, Display(Name = OperatorLabels.Contacts.OrganisationNameField), Required(ErrorMessage = OperatorLabels.Contacts.NameRequired), StringLength(ContactDirectoryPolicy.MaximumNameLength, ErrorMessage = OperatorLabels.TooLongFormat)]
    public string Name { get; set; } = string.Empty;
    [BindProperty, Display(Name = OperatorLabels.Contacts.EmailField), StringLength(ContactDirectoryPolicy.MaximumEmailLength, ErrorMessage = OperatorLabels.TooLongFormat)]
    public string? Email { get; set; }
    [BindProperty, Display(Name = OperatorLabels.Contacts.PhoneField), StringLength(ContactDirectoryPolicy.MaximumTelephoneLength, ErrorMessage = OperatorLabels.TooLongFormat)]
    public string? Telephone { get; set; }
    [BindProperty, Display(Name = OperatorLabels.Contacts.AddressField), StringLength(ContactDirectoryPolicy.MaximumAddressLength, ErrorMessage = OperatorLabels.TooLongFormat)]
    public string? Address { get; set; }
    [BindProperty, Display(Name = OperatorLabels.Contacts.PostcodeField), StringLength(ContactDirectoryPolicy.MaximumPostcodeLength, ErrorMessage = OperatorLabels.TooLongFormat)]
    public string? Postcode { get; set; }
    [BindProperty, Display(Name = OperatorLabels.PrincipalAdministration.CodeField), StringLength(OrganizationAdministrationPolicy.MaximumPrincipalCodeLength, ErrorMessage = OperatorLabels.TooLongFormat)]
    public string? PrincipalCode { get; set; }
    [BindProperty] public CaseInspectionMode PrincipalInspectionMode { get; set; } = CaseInspectionMode.PhysicalAddress;
    [BindProperty] public Guid[] AssociatedPrincipalIds { get; set; } = [];

    public bool CreateDialogOpen => CreateType is not null;
    public bool CanAssociateSelectedType => CreateType is { } role && role != ContactRole.Principal;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (CreateType is { } role && !Enum.IsDefined(role)) CreateType = null;
        if (CreateType is not null) ContactId = Guid.NewGuid();
        await LoadAsync(actor, cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostFindMatchesAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (!EnsureCreateType()) return await ReturnWizardAsync(actor, cancellationToken);
        PossibleMatches = await contacts.FindPossibleMatchesAsync(actor, Name, cancellationToken);
        MatchesChecked = !string.IsNullOrWhiteSpace(Name);
        return await ReturnWizardAsync(actor, cancellationToken);
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        if (!TryGetActor(out var actor)) return Forbid();
        if (!EnsureCreateType()) return await ReturnWizardAsync(actor, cancellationToken);
        if (!IsOperationKeyValid(OperationKey))
        {
            ModelState.AddModelError(string.Empty, OperatorLabels.Contacts.NewFormExpired);
        }
        if (!Enum.IsDefined(PrincipalInspectionMode))
        {
            ModelState.AddModelError(nameof(PrincipalInspectionMode), OperatorLabels.Contacts.SelectInspectionType);
        }

        if (ModelState.IsValid)
        {
            try
            {
                await administration.SaveAsync(BuildSaveRequest(actor), cancellationToken);
                TempData["AdministrationStatus"] = OperatorLabels.Contacts.Saved;
                return RedirectToPage(new { Search, Type });
            }
            catch (ContactDirectoryException exception)
            {
                ModelState.AddModelError(string.Empty, OperatorLabels.Contacts.ErrorMessage(exception.Error));
            }
            catch (ArgumentException exception)
            {
                // A named field error is keyed to its own control; every other
                // refusal keeps the general notice. The dialog's summary shows
                // each once (#1550).
                if (exception.ParamName == nameof(Telephone))
                {
                    ModelState.AddModelError(nameof(Telephone), OperatorLabels.Contacts.PhoneMustBeDigits);
                }
                else if (exception.ParamName == nameof(PrincipalCode))
                {
                    ModelState.AddModelError(nameof(PrincipalCode), OperatorLabels.PrincipalAdministration.CodeLettersAndDigitsOnly(OperatorLabels.PrincipalAdministration.CodeField));
                }
                else
                {
                    ModelState.AddModelError(string.Empty, OperatorLabels.Contacts.DetailsNotAccepted);
                }
            }
        }

        return await ReturnWizardAsync(actor, cancellationToken);
    }

    private SaveContactRequest BuildSaveRequest(ActionActor actor)
    {
        var selectedRole = CreateType!.Value;
        return new(
            actor,
            ContactId == Guid.Empty ? Guid.NewGuid() : ContactId,
            0,
            Name,
            Email,
            Telephone,
            Address,
            Postcode,
            true,
            selectedRole,
            selectedRole == ContactRole.Principal ? PrincipalCode : null,
            PrincipalInspectionMode,
            selectedRole == ContactRole.Principal
                ? []
                : (AssociatedPrincipalIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray(),
            OperationKey);
    }

    private bool EnsureCreateType()
    {
        if (CreateType is { } role && Enum.IsDefined(role)) return true;
        ModelState.AddModelError(string.Empty, OperatorLabels.Contacts.ChooseType);
        return false;
    }

    private async Task<IActionResult> ReturnWizardAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        await LoadAsync(actor, cancellationToken);
        return Page();
    }

    // The Principal choices serve the create dialog and the Linked principals column.
    private async Task LoadAsync(ActionActor actor, CancellationToken cancellationToken)
    {
        PrincipalChoices = await contacts.ListPrincipalChoicesAsync(actor, contactId: null, cancellationToken);
        // The selected type opens at the requested page; with no type every panel shows its first page.
        PageNumber = Type is null ? 1 : ContactDirectoryPolicy.NormalizePage(PageNumber);
        var roles = Type is { } selected ? new[] { selected } : Enum.GetValues<ContactRole>();
        var pages = await Task.WhenAll(roles.Select(role =>
            contacts.ListAsync(new(actor, role, Search, PageNumber), cancellationToken)));
        Contacts = [.. pages.SelectMany(page => page.Items)];
        if (whatsAppBridge.IsConfigured)
        {
            ConfirmedChats = await readWhatsAppChats.CountConfirmedAsync(
                actor, [.. Contacts.Select(contact => contact.OrganizationId)], cancellationToken);
        }
        TypesWithNextPage = roles.Zip(pages).Where(read => read.Second.HasNextPage).Select(read => read.First).ToHashSet();
    }

    /// <summary>The codes of the active Principals a contact is linked to, in the choices' order.</summary>
    public string[] LinkedPrincipalCodes(ContactDirectoryRecord contact) =>
        [.. PrincipalChoices.Where(choice => contact.LinkedPrincipalIds?.Contains(choice.Principal.Id) == true).Select(choice => choice.Principal.Code)];
}
