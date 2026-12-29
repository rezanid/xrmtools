#nullable enable
namespace XrmTools.DataverseExplorer.Services;

using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XrmTools.Core.Helpers;
using XrmTools.DataverseExplorer.Models;
using XrmTools.Environments;
using XrmTools.Logging.Compatibility;
using XrmTools.WebApi;
using XrmTools.WebApi.Entities;
using XrmTools.WebApi.Methods;
using XrmTools.WebApi.Types;

/// <summary>
/// Implementation of the explorer data service.
/// Loads built-in artifacts. Loaded state belongs to the tree session, not a shared cache.
/// </summary>
[Export(typeof(IExplorerDataService))]
[method: ImportingConstructor]
internal sealed class ExplorerDataService(
    [Import] IWebApiService webApi,
    [Import] ILogger<ExplorerDataService> logger,
    [Import] IExplorerTableMetadataClient tableMetadata) : IExplorerDataService
{
    private const string assemblyColumns = "name,version,isolationmode,publickeytoken,sourcetype,description,modifiedon";
    private const string packageColumns = "pluginpackageid,name,version,modifiedon";
    private const string plugintypesQuery = "plugintypes?" +
        "$filter=_pluginassemblyid_value eq '{0}'" +
        "&$select=name,typename,friendlyname,description,workflowactivitygroupname,modifiedon&" +
        "$expand=plugintype_sdkmessageprocessingstep(" +
            "$select=name,stage,asyncautodelete,description,filteringattributes,invocationsource,mode,rank,sdkmessageid,statecode,supporteddeployment,modifiedon;" +
            "$expand=sdkmessageprocessingstepid_sdkmessageprocessingstepimage(" +
                "$select=name,imagetype,messagepropertyname,attributes,entityalias,modifiedon))," +
        "CustomAPIId($select=name,displayname,uniquename,isfunction,bindingtype,workflowsdkstepenabled,isprivate,statecode,allowedcustomprocessingsteptype,executeprivilegename,boundentitylogicalname,description,statuscode,modifiedon;" +
            "$expand=CustomAPIRequestParameters($select=displayname,uniquename,name,statecode,statuscode,logicalentityname,description,type,isoptional)," +
            "CustomAPIResponseProperties($select=displayname,uniquename,name,statecode,statuscode,logicalentityname,description,type))";

    private readonly ILogger _logger = logger;
    public Task<IEnumerable<PackageNode>> LoadPackagesAsync(CancellationToken cancellationToken, Guid? solutionId = null) =>
        LoadPackagesAsync(cancellationToken, solutionId, null);

    private async Task<IEnumerable<PackageNode>> LoadPackagesAsync(CancellationToken cancellationToken, Guid? solutionId, Guid? id)
    {
        var query = solutionId is { } solution
            ? BuildSolutionQuery("pluginpackages", "pluginpackage", packageColumns, solution, id)
            : $"pluginpackages?$select={packageColumns}&$orderby=name" +
                (id.HasValue ? "&$filter=pluginpackageid eq " + id : "");
        var response = await webApi.RetrieveMultipleAsync<PluginPackage>(query, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return response.Value.Select(package =>
        {
            var node = new PackageNode
            {
                Id = package.Id.ToString(), PackageId = package.Id ?? Guid.Empty,
                DisplayName = package.Name ?? "Unknown Package", Version = package.Version,
                ModifiedOn = package.ModifiedOn, ImageMoniker = KnownMonikers.NuGet,
            };
            node.ReloadAsync = async token => (await LoadPackagesAsync(token, solutionId, node.PackageId)).SingleOrDefault();
            node.LoadChildrenAsync = async token =>
            {
                var assemblies = await LoadAssembliesAsync(token, node.PackageId);
                token.ThrowIfCancellationRequested();
                node.Children.Clear();
                foreach (var assembly in assemblies)
                {
                    assembly.Parent = node;
                    node.Children.Add(assembly);
                }
            };
            return node;
        }).ToList();
    }

    public Task<IEnumerable<AssemblyNode>> LoadAssembliesAsync(CancellationToken cancellationToken, Guid? packageId = null, Guid? solutionId = null) =>
        LoadAssembliesAsync(cancellationToken, packageId, solutionId, null);

    private async Task<IEnumerable<AssemblyNode>> LoadAssembliesAsync(CancellationToken cancellationToken, Guid? packageId, Guid? solutionId, Guid? id)
    {
        ODataQueryResponse<PluginAssembly>? queryResponse;
        try
        {
            var query = solutionId is { } solution
                ? BuildSolutionQuery("pluginassemblies", "pluginassembly", "pluginassemblyid," + assemblyColumns, solution, id, standaloneAssembly: true)
                : $"pluginassemblies?$select={assemblyColumns}&$filter=_packageid_value eq {packageId?.ToString() ?? "null"}" +
                    (id.HasValue ? " and pluginassemblyid eq " + id : "") + "&$orderby=name";
            queryResponse = await webApi.RetrieveMultipleAsync<PluginAssembly>(query, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (!AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _logger.LogError(ex, "Error loading assemblies from Dataverse.");
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var assemblies = new List<AssemblyNode>();
        foreach (var assembly in queryResponse.Value)
        {
            var assemblyId = assembly.Id ?? Guid.Empty;
            var node = new AssemblyNode
            {
                ImageMoniker = KnownMonikers.Assembly,
                Id = assemblyId.ToString(),
                AssemblyId = assemblyId,
                DisplayName = assembly.Name ?? "Unknown Assembly",
                Description = assembly.Description ?? string.Empty,
                PublicKeyToken = assembly.PublicKeyToken,
                Version = assembly.Version,
                IsolationMode = assembly.IsolationMode?.ToString(),
                SourceType = assembly.SourceType?.ToString(),
                ModifiedOn = assembly.ModifiedOn,
                AreChildrenLoaded = false
            };
            node.LoadChildrenAsync = token => LoadAssemblyChildrenAsync(node, token);
            node.ReloadAsync = async token => (await LoadAssembliesAsync(token, packageId, solutionId, assemblyId)).SingleOrDefault();
            assemblies.Add(node);
        }

        return assemblies;
    }

    private static string BuildSolutionQuery(string entitySet, string entity, string columns, Guid solutionId,
        Guid? id, bool standaloneAssembly = false)
    {
        var primaryKey = entity + "id";
        var attributes = string.Concat(columns.Split(',').Select(column => $"<attribute name='{column}'/>"));
        var conditions = id.HasValue ? $"<condition attribute='{primaryKey}' operator='eq' value='{id}'/>" : "";
        if (standaloneAssembly) conditions += "<condition attribute='packageid' operator='null'/>";
        var filter = conditions.Length == 0 ? "" : $"<filter>{conditions}</filter>";
        var membership = $"<link-entity name='solutioncomponent' from='objectid' to='{primaryKey}' link-type='exists'>" +
            $"<filter><condition attribute='solutionid' operator='eq' value='{solutionId}'/></filter></link-entity>";
        return entitySet + "?fetchXml=" + Uri.EscapeDataString(
            $"<fetch><entity name='{entity}'>{attributes}<order attribute='name'/>{filter}{membership}</entity></fetch>");
    }

    public async Task<IEnumerable<ExplorerNodeBase>> LoadAssemblyChildrenAsync(AssemblyNode assembly, CancellationToken cancellationToken)
    {
        ODataQueryResponse<PluginType>? queryResponse;
        try
        {
            queryResponse= await webApi.RetrieveMultipleAsync<PluginType>(
                plugintypesQuery.FormatWith(assembly.AssemblyId), cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (!AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _logger.LogError(ex, "Error loading plugin types for assembly {0}", assembly.DisplayName);
            throw;
        }
        cancellationToken.ThrowIfCancellationRequested();
        assembly.Children.Clear();
        foreach (var plugin in queryResponse.Value)
        {
            if (plugin.CustomApi is { Count: > 0 })
            {
                foreach (var api in plugin.CustomApi)
                {
                    assembly.Children.Add(ConvertToCustomApi(api, plugin, assembly));
                }
            }
            else
            {
                assembly.Children.Add(ConvertToPluginNode(plugin, assembly));
            }
        }
        assembly.AreChildrenLoaded = true;
        return assembly.Children;
    }

    public Task<IEnumerable<TableNode>> LoadTablesAsync(CancellationToken cancellationToken, Guid? solutionId = null) =>
        LoadTablesAsync(cancellationToken, null, solutionId);

    public Task<ExplorerSolution[]> ListSolutionsAsync(CancellationToken cancellationToken) =>
        tableMetadata.ListSolutionsAsync(cancellationToken);

    private async Task<IEnumerable<TableNode>> LoadTablesAsync(CancellationToken cancellationToken, string? logicalName, Guid? solutionId)
    {
        ExplorerTable[] result;
        try
        {
            result = await tableMetadata.ListAsync(logicalName, cancellationToken, solutionId);
        }
        catch (Exception ex) when (!AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _logger.LogError(ex, "Error loading tables from Dataverse.");
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var tables = new List<TableNode>(result.Length);
        foreach (var table in result)
        {
            var tableNode = new TableNode
            {
                ImageMoniker = KnownMonikers.Table,
                Id = table.MetadataId?.ToString() ?? table.LogicalName,
                LogicalName = table.LogicalName,
                DisplayName = table.DisplayName,
                Description = table.Description,
                SchemaName = table.SchemaName,
                EntitySetName = table.EntitySetName,
                TableType = table.TableType,
                PrimaryIdAttribute = table.PrimaryIdAttribute,
                PrimaryNameAttribute = table.PrimaryNameAttribute,
                OwnershipType = table.OwnershipType,
                ModifiedOn = table.ModifiedOn,
                AreChildrenLoaded = false,
            };

            tableNode.LoadChildrenAsync = token => LoadTableChildrenAsync(tableNode, token);
            tableNode.ReloadAsync = async token => (await LoadTablesAsync(token, tableNode.LogicalName, solutionId)).SingleOrDefault();
            tables.Add(tableNode);
        }

        return tables;
    }

    public async Task<IEnumerable<ExplorerNodeBase>> LoadTableChildrenAsync(TableNode table, CancellationToken cancellationToken)
    {
        ExplorerTableChildren children;
        try
        {
            children = await tableMetadata.ReadChildrenAsync(table.LogicalName, cancellationToken);
        }
        catch (Exception ex) when (!AuthenticationCoordinator.IsAuthenticationFailure(ex))
        {
            _logger.LogError(ex, "Error loading metadata for table {0}", table.LogicalName);
            throw;
        }

        cancellationToken.ThrowIfCancellationRequested();
        table.Children.Clear();
        var metadata = children.Metadata;

        var columnsGroup = CreateTableGroupNode(table, "Columns", KnownMonikers.Column);
        foreach (var attribute in metadata.Columns)
        {
            if (!string.IsNullOrWhiteSpace(attribute.AttributeOf)) continue;
            columnsGroup.Children.Add(new TableColumnNode
            {
                ImageMoniker = KnownMonikers.Column,
                Id = $"{table.LogicalName}:column:{attribute.LogicalName ?? attribute.SchemaName ?? Guid.NewGuid().ToString()}",
                LogicalName = attribute.LogicalName ?? string.Empty,
                DisplayName = attribute.DisplayName,
                Description = attribute.Description,
                SchemaName = attribute.SchemaName,
                ColumnType = attribute.ColumnType,
                IsPrimaryId = attribute.IsPrimaryId,
                IsPrimaryName = attribute.IsPrimaryName,
                IsCustom = attribute.IsCustom,
                ModifiedOn = attribute.ModifiedOn,
                Parent = columnsGroup,
            });
        }
        table.Children.Add(columnsGroup);

        var relationshipsGroup = CreateTableGroupNode(table, "Relations", KnownMonikers.Relationship);
        foreach (var relation in metadata.Relations)
        {
            string kind = relation.Kind switch
            {
                DataverseRelationshipKind.ManyToOne => "Many-To-One",
                DataverseRelationshipKind.OneToMany => "One-To-Many",
                DataverseRelationshipKind.ManyToMany => "Many-To-Many",
                _ => throw new InvalidOperationException("The backend returned an unknown relationship type.")
            };
            relationshipsGroup.Children.Add(CreateRelationshipNode(kind, relation, table, relationshipsGroup));
        }
        table.Children.Add(relationshipsGroup);

        var keysGroup = CreateTableGroupNode(table, "Keys", KnownMonikers.Key);
        foreach (var key in metadata.Keys)
        {
            keysGroup.Children.Add(new TableKeyNode
            {
                ImageMoniker = KnownMonikers.Key,
                Id = $"{table.LogicalName}:key:{key.LogicalName ?? key.SchemaName ?? Guid.NewGuid().ToString()}",
                LogicalName = key.LogicalName ?? string.Empty,
                DisplayName = key.DisplayName,
                Description = string.Empty,
                SchemaName = key.SchemaName,
                KeyAttributes = key.KeyAttributes is { Length: > 0 } ? string.Join(", ", key.KeyAttributes) : string.Empty,
                ODataKeyColumns = key.KeyAttributes,
                ModifiedOn = null,
                Parent = keysGroup,
            });
        }
        table.Children.Add(keysGroup);

        var formsGroup = CreateTableGroupNode(table, "Forms", KnownMonikers.Dialog);
        foreach (var form in children.Forms)
        {
            formsGroup.Children.Add(new TableFormNode
            {
                ImageMoniker = KnownMonikers.Dialog,
                Id = form.FormId.ToString(),
                FormId = form.FormId ?? Guid.Empty,
                DisplayName = string.IsNullOrWhiteSpace(form.Name) ? "Form" : form.Name,
                Description = form.Description ?? string.Empty,
                FormType = ((FormViewType?)form.Type).ToString(),
                FormActivationState = ((FormActivationState?)form.FormActivationState).ToString(),
                FormPresentation = ((FormPresentation?)form.FormPresentation).ToString(),
                IsDefault = form.IsDefault.ToString(),
                PublishedOn = form.PublishedOn.ToString(),
                UniqueName = form.UniqueName,
                Parent = formsGroup,
            });
        }
        table.Children.Add(formsGroup);

        var viewsGroup = CreateTableGroupNode(table, "Views", KnownMonikers.QueryView);
        foreach (var view in children.Views)
        {
            viewsGroup.Children.Add(new TableViewNode
            {
                ImageMoniker = KnownMonikers.QueryView,
                Id = view.SavedQueryId.ToString(),
                ViewId = view.SavedQueryId ?? Guid.Empty,
                DisplayName = string.IsNullOrWhiteSpace(view.Name) ? "View" : view.Name,
                Description = view.Description ?? string.Empty,
                QueryType = view.QueryType.ToString(),
                IsQuickFindQuery = view.IsQuickFindQuery,
                IsDefault = view.IsDefault,
                ModifiedOn = view.ModifiedOn,
                Parent = viewsGroup,
            });
        }
        table.Children.Add(viewsGroup);

        table.AreChildrenLoaded = true;
        return table.Children;
    }

    private static PluginTypeNode ConvertToPluginNode(PluginType plugin, AssemblyNode assembly)
    {
        var pluginNode = new PluginTypeNode
        {
            ImageMoniker = KnownMonikers.Part,
            Id = (plugin.Id ?? Guid.Empty).ToString(),
            PluginTypeId = plugin.Id ?? Guid.Empty,
            DisplayName = plugin.FriendlyName ?? plugin.TypeName ?? "Unknown Type",
            Description = plugin.Description ?? string.Empty,
            TypeName = plugin.TypeName,
            FriendlyName = plugin.FriendlyName,
            WorkflowActivityGroupName = plugin.WorkflowActivityGroupName,
            ModifiedOn = plugin.ModifiedOn,
            Parent = assembly,
            AreChildrenLoaded = false
        };
        pluginNode.Children.Clear();
        foreach (var step in plugin.Steps)
        {
            pluginNode.Children.Add(ConvertToPluginStepNode(step, pluginNode));
        }
        pluginNode.AreChildrenLoaded = true;
        return pluginNode;
    }

    private static CustomApiNode ConvertToCustomApi(CustomApi api, PluginType plugin, AssemblyNode assembly)
    {
        var apiNode = new CustomApiNode
        {
            ImageMoniker = KnownMonikers.WebAPI,
            Id = (api.Id ?? Guid.Empty).ToString(),
            CustomApiId = api.Id ?? Guid.Empty,
            DisplayName = api.DisplayName ?? api.Name ?? "Unknown API",
            Description = api.Description ?? string.Empty,
            Name = api.Name,
            ModifiedOn = api.ModifiedOn,
            Parent = assembly,
            TypeName = plugin.TypeName,
            AreChildrenLoaded = false
        };
        apiNode.Children.Clear();
        foreach (var input in api.RequestParameters)
        {
            apiNode.Children.Add(new CustomApiParameterNode
            {
                ImageMoniker = KnownMonikers.Parameter,
                Id = (input.Id ?? Guid.Empty).ToString(),
                ParameterId = input.Id ?? Guid.Empty,
                DisplayName = input.Name ?? "Unknown Input Parameter",
                Description = string.Empty,
                Name = input.Name,
                ParameterType = input.Type.ToString(),
                IsOptional = input.IsOptional,
                ModifiedOn = null,
                Parent = apiNode
            });
        }
        foreach (var output in api.ResponseProperties)
        {
            apiNode.Children.Add(new CustomApiResponseNode
            {
                ImageMoniker = KnownMonikers.Property,
                Id = (output.Id ?? Guid.Empty).ToString(),
                ResponseId = output.Id ?? Guid.Empty,
                DisplayName = output.Name ?? "Unknown Response Property",
                Description = string.Empty,
                Name = output.Name,
                PropertyType = output.Type.ToString(),
                ModifiedOn = null,
                Parent = apiNode
            });
        }
        apiNode.AreChildrenLoaded = true;
        return apiNode;
    }

    private static PluginStepNode ConvertToPluginStepNode(SdkMessageProcessingStep step, PluginTypeNode plugin)
    {
        var stepNode = new PluginStepNode
        {
            ImageMoniker = KnownMonikers.Step,
            Id = (step.Id ?? Guid.Empty).ToString(),
            StepId = step.Id ?? Guid.Empty,
            DisplayName = step.Name ?? "Unknown Step",
            Description = step.Description ?? string.Empty,
            FilteringAttributes = step.FilteringAttributes,
            AsyncAutoDelete = step.AsyncAutoDelete,
            InvocationSource = step.InvocationSource.ToString(),
            Mode = step.Mode.ToString(),
            Rank = step.Rank,
            Parent = plugin,
            SdkMessageId = step.SdkMessageFilter?.SdkMessageId?.ToString(),
            Stage = step.Stage.ToString(),
            StateCode = step.StateCode.ToString(),
            SupportedDeployment = step.SupportedDeployment.ToString(),
            ModifiedOn = step.ModifiedOn,
            AreChildrenLoaded = true
        };
        stepNode.Children.Clear();
        foreach (var image in step.Images)
        {
            stepNode.Children.Add(ConvertToStepImage(image, stepNode));
        }
        stepNode.AreChildrenLoaded = true;
        return stepNode;
    }

    private static PluginImageNode ConvertToStepImage(SdkMessageProcessingStepImage image, PluginStepNode step) => new()
    {
        ImageMoniker = KnownMonikers.Image,
        Id = (image.Id ?? Guid.Empty).ToString(),
        ImageId = image.Id ?? Guid.Empty,
        ImageType = image.ImageType.ToString(),
        Description = image.Description ?? string.Empty,
        DisplayName = image.Name ?? "Unknown Image",
        EntityAlias = image.EntityAlias ?? string.Empty,
        Attributes = image.Attributes ?? string.Empty,
        MessagePropertyName = image.MessagePropertyName ?? string.Empty,
        ModifiedOn = image.ModifiedOn,
        Parent = step,
    };

    private static TableGroupNode CreateTableGroupNode(TableNode table, string groupName, ImageMoniker imageMoniker)
    {
        return new TableGroupNode
        {
            Id = $"{table.LogicalName}:{groupName}",
            DisplayName = groupName,
            Description = string.Empty,
            GroupName = groupName,
            ImageMoniker = imageMoniker,
            Parent = table,
        };
    }

    private static TableRelationshipNode CreateRelationshipNode(
        string relationType,
        DataverseRelationshipMetadata relation,
        TableNode table,
        ExplorerNodeBase parent)
    {
        var safeSchemaName = string.IsNullOrWhiteSpace(relation.SchemaName) ? "Relationship" : relation.SchemaName;
        bool fromReferencingSide = relation.Kind == DataverseRelationshipKind.ManyToOne ||
            (relation.Kind == DataverseRelationshipKind.ManyToMany &&
                !string.Equals(table.LogicalName, relation.ReferencedEntity, StringComparison.OrdinalIgnoreCase));
        string? navigation = fromReferencingSide ? relation.ReferencingNavigationProperty : relation.ReferencedNavigationProperty;
        string? partnerTable = fromReferencingSide ? relation.ReferencedEntity : relation.ReferencingEntity;
        string? partnerNavigation = fromReferencingSide ? relation.ReferencedNavigationProperty : relation.ReferencingNavigationProperty;
        // A self-referencing 1:N relationship appears twice in Explorer, once for each direction.
        if (relation.Kind != DataverseRelationshipKind.ManyToMany &&
            string.Equals(table.LogicalName, partnerTable, StringComparison.OrdinalIgnoreCase))
            partnerNavigation = null;

        return new TableRelationshipNode
        {
            ImageMoniker = KnownMonikers.Relationship,
            Id = $"{relationType}:{safeSchemaName}",
            DisplayName = safeSchemaName,
            Description = relationType,
            SchemaName = safeSchemaName,
            RelationType = relationType,
            ReferencedEntity = relation.ReferencedEntity,
            ReferencedAttribute = relation.ReferencedAttribute,
            ReferencingEntity = relation.ReferencingEntity,
            ReferencingAttribute = relation.ReferencingAttribute,
            IntersectEntityName = relation.IntersectEntityName,
            ODataRelationship = string.IsNullOrWhiteSpace(navigation) ? null : new(navigation!, partnerTable, partnerNavigation),
            Parent = parent,
        };
    }

}

#nullable restore
