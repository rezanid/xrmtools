#nullable enable
namespace XrmTools;

using System;
using System.ComponentModel;
using System.Linq;
using System.Diagnostics.CodeAnalysis;

[DisplayName("Power Platform Environment")]
[Description("Properties of a Power Platform environment.")]
[DefaultProperty(nameof(Name))]
//[TypeConverter(typeof(DataverseEnvironmentConverter))]
public record DataverseEnvironment
{
    private string? _url = string.Empty;
    private string? _connectionstring = string.Empty;
    private bool isValidConnectionString = false;

    [DisplayName("Environment Name")]
    [Description("The name of the environment, so you can easily identify it.")]
    [DefaultValue("Contoso Dev")]
    public string? Name { get; set; }

    [DisplayName("Environment URL")]
    [Description("The URL of the environment.")]
    [DefaultValue("https://contoso.crm.dynamics.com")]
    [ReadOnly(true)]
    //[Browsable(false)]
    public string? Url { get => _url; }

    [Browsable(false)]
    public Uri? BaseServiceUrl => new(new Uri(Url!), "/api/data/v9.2/");

    [DisplayName("Connection String")]
    [Description("The connection string to the environment according to https://learn.microsoft.com/en-us/power-apps/developer/data-platform/xrm-tooling/use-connection-strings-xrm-tooling-connect.")]
    [DefaultValue("AuthType=OAuth;Url=https://contoso.crm.dynamics.com;Integrated Security=True")]
    public string? ConnectionString
    {
        get => _connectionstring;
        set
        {
            _connectionstring = value;
            var segments = value?.Split([';'], StringSplitOptions.RemoveEmptyEntries);
            if (segments is null)
            {
                _url = null;
                isValidConnectionString = false;
                return;
            }
            if (segments.Length == 1 && segments[0].IndexOf('=') < 0)
            {
                _url = segments[0];
                if (!_url.StartsWith("https://")) { _url = "https://" + _url; }
            }
            else
            {
                _url = segments.Select(s => s.Split(new[] { '=' }, 2))
                    .FirstOrDefault(s => s.Length == 2 && (s[0].Trim().Equals("Url", StringComparison.OrdinalIgnoreCase) ||
                        s[0].Trim().Equals("Uri", StringComparison.OrdinalIgnoreCase) ||
                        s[0].Trim().Equals("Resource", StringComparison.OrdinalIgnoreCase)))?[1].Trim();
            }
            isValidConnectionString = !string.IsNullOrWhiteSpace(value) && !string.IsNullOrWhiteSpace(_url) && Uri.TryCreate(_url, UriKind.Absolute, out _);
        }
    }

    public bool AllowCookies { get; set; } = false;

    [MemberNotNullWhen(true, nameof(Url), nameof(ConnectionString))]
    [Browsable(false)]
    public bool IsValid { get => isValidConnectionString; }

    [Browsable(false)]
    public bool IsAutehnticated { get; set; }

    /// <summary>
    /// The immutable ID of the saved profile this environment came from. A recreated profile with the same name or
    /// connection gets another ID, so it is a different environment.
    /// </summary>
    [Browsable(false)]
    public Guid? ProfileId { get; set; }

    public virtual bool Equals(DataverseEnvironment? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;

        // Only consider the profile identity, Url and ConnectionString in equality
        return ProfileId == other.ProfileId &&
            ((Name is null && other.Name is null && string.IsNullOrEmpty(ConnectionString) && string.IsNullOrEmpty(other.ConnectionString))
            || (Name is not null && other.Name is not null && ConnectionString == other.ConnectionString));
    }

    public override int GetHashCode()
    {
        int hash = 17;
        //hash = hash * 23 + (Url?.GetHashCode() ?? 0);
        hash = hash * 23 + (ConnectionString?.GetHashCode() ?? 0);
        return hash;
    }

    //public override string? ToString()
    //{
    //    return !string.IsNullOrEmpty(Name) ? Name : "New";
    //}

    public static DataverseEnvironment Empty => new();

}
#nullable restore
