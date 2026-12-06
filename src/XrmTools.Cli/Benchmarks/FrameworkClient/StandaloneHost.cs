namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit;
}

namespace XrmTools
{
    internal sealed class DataverseEnvironment(string name, Uri url)
    {
        public string Name { get; } = name;
        public Uri BaseServiceUrl { get; } = url;
    }
}

namespace XrmTools.Options
{
    internal sealed class GeneralOptions
    {
        public string? Proxy => null;
        public static Task<GeneralOptions> GetLiveInstanceAsync() =>
            throw new InvalidOperationException("The standalone benchmark requires an active worker process.");
    }
}
