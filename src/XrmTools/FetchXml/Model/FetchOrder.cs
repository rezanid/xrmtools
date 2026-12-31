namespace XrmTools.FetchXml.Model;
using System;
using System.Collections.Generic;

/// <summary>
/// Represents <order .../>.
/// </summary>
#if XRMTOOLS_FETCHXML_ONLY
internal
#else
public
#endif
sealed class FetchOrder
{
    /// <summary>
    /// attribute="name"
    /// </summary>
    public string Attribute { get; set; }
    /// <summary>
    /// descending="true|false"
    /// </summary>
    public bool Descending { get; set; }
    /// <summary>
    /// alias-based ordering (rare)
    /// </summary>
    public string Alias { get; set; }

    public Dictionary<string, string> Extras { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}
