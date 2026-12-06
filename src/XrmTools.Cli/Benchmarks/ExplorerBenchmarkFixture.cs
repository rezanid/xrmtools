namespace XrmTools.Cli.Benchmarks;

internal static class ExplorerBenchmarkFixture
{
    public const string Organization = "https://contoso.crm.dynamics.com";
    public const string Profile = "ExplorerBenchmark";
    public const string Table = "account";
    public const string Forms = "/api/data/v9.2/systemforms?$select=formid,name,description,type,formactivationstate,formpresentation,isdefault,publishedon,uniquename&$filter=objecttypecode eq 'account'";
    public const string Views = "/api/data/v9.2/savedqueries?$select=savedqueryid,name,description,querytype,isquickfindquery,isdefault,modifiedon&$filter=returnedtypecode eq 'account'";
}
