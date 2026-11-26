namespace MatBu.Pages.Settings;

/// <summary>
/// The connections of MatBu to other Mat apps (MatPlatform contract 2): the Connections area (<c>&lt;mat-connections /&gt;</c>) shows what MatBu uses (the sign-in
/// through MatIdentity, the mail through MatSMTP), how each was set (by the variables of a broker such as Mattiverse, or by hand here) and the form for the values
/// by hand. Only administrators (the page and <c>MatPlatformOptions.ConnectionsAccess</c> in Program.cs).
/// </summary>
public sealed class ConnectionsModel : AppPageModel
{
    public void OnGet() => Biz.RequireAdmin();
}
