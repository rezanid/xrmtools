#Requires -Version 7.5
<#
.SYNOPSIS
    Creates the Equipment Rental schema in a Dataverse environment through the Web API metadata endpoints.

.DESCRIPTION
    This is the authoring bootstrap for the sample. It creates, in dependency order and only when missing:

      1. The unmanaged EquipmentRental solution (publisher XrmTools, prefix xrmt).
      2. The global choice xrmt_conditiongrade.
      3. Six custom tables, their columns, relationships (including the customer lookup and the N:N),
         calculated columns and status reasons.
      4. Two custom columns on the standard account table.
      5. The JSON environment variable xrmt_FixtureStamp (definition only; provisioning writes its value).
      6. Alternate keys, waiting until every key index is Active.

    Every component is created with the MSCRM.SolutionUniqueName header, so it lands in the solution. Existing
    components are never altered or deleted; re-running the script only fills gaps. After the first run the
    source-controlled solution (solution/src) is the source of truth: deploy it with Deploy-EquipmentRentalSolution.ps1
    and pull maker-portal changes back with Sync-EquipmentRentalSolution.ps1.

    Target identity and the publisher are verified before any write. See EquipmentRental.Target.psm1 for the
    variables that supply the target and credentials.

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/New-EquipmentRentalSchema.ps1 -EnvironmentUrl https://contoso.crm.dynamics.com/ -OrganizationId <guid> -WhatIf
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $EnvironmentUrl,
    [guid] $OrganizationId,
    [object] $Connection,
    [string] $SolutionUniqueName = 'EquipmentRental'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Target.psm1') -Force

#region Metadata builders

$script:Language = 1033

function Label([string] $Text) {
    [ordered]@{
        '@odata.type'   = 'Microsoft.Dynamics.CRM.Label'
        LocalizedLabels = @([ordered]@{ '@odata.type' = 'Microsoft.Dynamics.CRM.LocalizedLabel'; Label = $Text; LanguageCode = $script:Language })
    }
}

function Requirement([bool] $Required) {
    [ordered]@{ Value = $(if ($Required) { 'ApplicationRequired' } else { 'None' }); CanBeChanged = $true; ManagedPropertyLogicalName = 'canmodifyrequirementlevelsettings' }
}

function Option([int] $Value, [string] $Text) { [ordered]@{ Value = $Value; Label = (Label $Text) } }

function Column {
    param(
        [string] $Type, [string] $SchemaName, [string] $DisplayName, [string] $Description,
        [switch] $Required, [hashtable] $Properties = @{}
    )
    $column = [ordered]@{
        '@odata.type' = "Microsoft.Dynamics.CRM.$($Type)AttributeMetadata"
        SchemaName    = $SchemaName
        DisplayName   = (Label $DisplayName)
        Description   = (Label $Description)
        RequiredLevel = (Requirement $Required)
    }
    foreach ($key in $Properties.Keys) { $column[$key] = $Properties[$key] }
    $column
}

function Text([string] $Schema, [string] $Display, [string] $Description, [int] $MaxLength, [switch] $Required, [string] $Format = 'Text', [switch] $Primary) {
    $properties = @{ MaxLength = $MaxLength; FormatName = @{ Value = $Format } }
    if ($Primary) { $properties.IsPrimaryName = $true }
    Column String $Schema $Display $Description -Required:$Required -Properties $properties
}
function Memo([string] $Schema, [string] $Display, [string] $Description, [int] $MaxLength) {
    Column Memo $Schema $Display $Description -Properties @{ MaxLength = $MaxLength; Format = 'TextArea' }
}
function WholeNumber([string] $Schema, [string] $Display, [string] $Description, [int] $Min = -2147483648, [int] $Max = 2147483647, [string] $Format = 'None', [switch] $Required) {
    Column Integer $Schema $Display $Description -Required:$Required -Properties @{ MinValue = $Min; MaxValue = $Max; Format = $Format }
}
function DecimalNumber([string] $Schema, [string] $Display, [string] $Description, [int] $Precision, [decimal] $Min, [decimal] $Max) {
    Column Decimal $Schema $Display $Description -Properties @{ Precision = $Precision; MinValue = $Min; MaxValue = $Max }
}
function Currency([string] $Schema, [string] $Display, [string] $Description, [switch] $Required, [decimal] $Min = 0) {
    # PrecisionSource 2: use the precision of the row's currency.
    Column Money $Schema $Display $Description -Required:$Required -Properties @{ PrecisionSource = 2; MinValue = $Min; MaxValue = 922337203685477 }
}
function YesNo([string] $Schema, [string] $Display, [string] $Description) {
    Column Boolean $Schema $Display $Description -Properties @{
        DefaultValue = $false
        OptionSet    = [ordered]@{
            '@odata.type' = 'Microsoft.Dynamics.CRM.BooleanOptionSetMetadata'
            TrueOption    = (Option 1 'Yes')
            FalseOption   = (Option 0 'No')
            OptionSetType = 'Boolean'
        }
    }
}
function DateColumn([string] $Schema, [string] $Display, [string] $Description, [ValidateSet('DateOnly', 'UserLocal', 'TimeZoneIndependent')][string] $Behavior, [switch] $Required) {
    $format = if ($Behavior -eq 'DateOnly') { 'DateOnly' } else { 'DateAndTime' }
    Column DateTime $Schema $Display $Description -Required:$Required -Properties @{ Format = $format; DateTimeBehavior = @{ Value = $Behavior } }
}
function LocalChoice([string] $Schema, [string] $Display, [string] $Description, [object[]] $Options, [switch] $Required, [switch] $Multiple) {
    $type = if ($Multiple) { 'MultiSelectPicklist' } else { 'Picklist' }
    Column $type $Schema $Display $Description -Required:$Required -Properties @{
        OptionSet = [ordered]@{ '@odata.type' = 'Microsoft.Dynamics.CRM.OptionSetMetadata'; IsGlobal = $false; OptionSetType = 'Picklist'; Options = $Options }
    }
}
function GlobalChoice([string] $Schema, [string] $Display, [string] $Description, [string] $OptionSetName, [switch] $Required) {
    $column = Column Picklist $Schema $Display $Description -Required:$Required
    # Replaced by the option set's MetadataId once it exists; the bind needs the ID.
    $column['GlobalOptionSet@odata.bind'] = "{global:$OptionSetName}"
    $column
}

function Cascade([ValidateSet('Referential', 'Restrict', 'Parental')][string] $Kind) {
    switch ($Kind) {
        'Referential' { [ordered]@{ Assign = 'NoCascade'; Delete = 'RemoveLink'; Reparent = 'NoCascade'; Share = 'NoCascade'; Unshare = 'NoCascade' } }
        'Restrict' { [ordered]@{ Assign = 'NoCascade'; Delete = 'Restrict'; Reparent = 'NoCascade'; Share = 'NoCascade'; Unshare = 'NoCascade' } }
        'Parental' { [ordered]@{ Assign = 'Cascade'; Delete = 'Cascade'; Reparent = 'Cascade'; Share = 'Cascade'; Unshare = 'Cascade' } }
    }
}

function OneToMany {
    param(
        [string] $SchemaName, [string] $Referenced, [string] $Referencing, [string] $LookupSchema, [string] $LookupDisplay,
        [string] $LookupDescription, [string] $Cascade, [switch] $Required, [switch] $Hierarchical, [switch] $NoLookup
    )
    $relationship = [ordered]@{
        '@odata.type'                = 'Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata'
        SchemaName                   = $SchemaName
        ReferencedEntity             = $Referenced
        ReferencedAttribute          = "$($Referenced)id"
        ReferencingEntity            = $Referencing
        IsHierarchical               = [bool]$Hierarchical
        CascadeConfiguration         = (Cascade $Cascade)
        AssociatedMenuConfiguration  = [ordered]@{ Behavior = 'UseCollectionName'; Group = 'Details'; Order = 10000 }
    }
    if (-not $NoLookup) {
        $relationship.Lookup = [ordered]@{
            '@odata.type' = 'Microsoft.Dynamics.CRM.LookupAttributeMetadata'
            SchemaName    = $LookupSchema
            DisplayName   = (Label $LookupDisplay)
            Description   = (Label $LookupDescription)
            RequiredLevel = (Requirement $Required)
        }
    }
    $relationship
}

#endregion

#region Calculated column formulas (classic calculated columns are defined as workflow XAML)

$script:XamlHeader = @'
<Activity x:Class="XrmWorkflow00000000000000000000000000000000" xmlns="http://schemas.microsoft.com/netfx/2009/xaml/activities" xmlns:mcwc="clr-namespace:Microsoft.Crm.Workflow.ClientActivities;assembly=Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:mva="clr-namespace:Microsoft.VisualBasic.Activities;assembly=System.Activities, Version=4.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:mxs="clr-namespace:Microsoft.Xrm.Sdk;assembly=Microsoft.Xrm.Sdk, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:mxswa="clr-namespace:Microsoft.Xrm.Sdk.Workflow.Activities;assembly=Microsoft.Xrm.Sdk.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" xmlns:s="clr-namespace:System;assembly=mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" xmlns:scg="clr-namespace:System.Collections.Generic;assembly=mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" xmlns:sco="clr-namespace:System.Collections.ObjectModel;assembly=mscorlib, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" xmlns:srs="clr-namespace:System.Runtime.Serialization;assembly=System.Runtime.Serialization, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089" xmlns:this="clr-namespace:" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
  <x:Members>
    <x:Property Name="InputEntities" Type="InArgument(scg:IDictionary(x:String, mxs:Entity))" />
    <x:Property Name="CreatedEntities" Type="InArgument(scg:IDictionary(x:String, mxs:Entity))" />
  </x:Members>
  <this:XrmWorkflow00000000000000000000000000000000.InputEntities>
    <InArgument x:TypeArguments="scg:IDictionary(x:String, mxs:Entity)" />
  </this:XrmWorkflow00000000000000000000000000000000.InputEntities>
  <this:XrmWorkflow00000000000000000000000000000000.CreatedEntities>
    <InArgument x:TypeArguments="scg:IDictionary(x:String, mxs:Entity)" />
  </this:XrmWorkflow00000000000000000000000000000000.CreatedEntities>
  <mva:VisualBasic.Settings>Assembly references and imported namespaces for internal implementation</mva:VisualBasic.Settings>
  <mxswa:Workflow>
    <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.ConditionSequence, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="ConditionStep1">
      <mxswa:ActivityReference.Arguments>
        <InArgument x:TypeArguments="x:Boolean" x:Key="Wait">False</InArgument>
      </mxswa:ActivityReference.Arguments>
      <mxswa:ActivityReference.Properties>
        <sco:Collection x:TypeArguments="Variable" x:Key="Variables">
          <Variable x:TypeArguments="x:Boolean" Default="False" Name="True" />
          <Variable x:TypeArguments="x:Object" Name="ConditionBranchStep2_1" />
        </sco:Collection>
        <sco:Collection x:TypeArguments="Activity" x:Key="Activities">
          <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.EvaluateExpression, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="EvaluateExpression">
            <mxswa:ActivityReference.Arguments>
              <InArgument x:TypeArguments="x:String" x:Key="ExpressionOperator">CreateCrmType</InArgument>
              <InArgument x:TypeArguments="s:Object[]" x:Key="Parameters">[New Object() { Microsoft.Xrm.Sdk.Workflow.WorkflowPropertyType.Boolean, "true" }]</InArgument>
              <InArgument x:TypeArguments="s:Type" x:Key="TargetType">
                <mxswa:ReferenceLiteral x:TypeArguments="s:Type" Value="x:Boolean" />
              </InArgument>
              <OutArgument x:TypeArguments="x:Object" x:Key="Result">[ConditionBranchStep2_1]</OutArgument>
            </mxswa:ActivityReference.Arguments>
          </mxswa:ActivityReference>
          <mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.ConditionBranch, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="ConditionBranchStep2">
            <mxswa:ActivityReference.Arguments>
              <InArgument x:TypeArguments="x:Boolean" x:Key="Condition">[True]</InArgument>
            </mxswa:ActivityReference.Arguments>
            <mxswa:ActivityReference.Properties>
              <mxswa:ActivityReference x:Key="Then" AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.Composite, Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35" DisplayName="ConditionBranchStep2">
                <mxswa:ActivityReference.Properties>
                  <sco:Collection x:TypeArguments="Variable" x:Key="Variables" />
                  <sco:Collection x:TypeArguments="Activity" x:Key="Activities">
'@

$script:XamlFooter = @'
                  </sco:Collection>
                </mxswa:ActivityReference.Properties>
              </mxswa:ActivityReference>
              <x:Null x:Key="Else" />
              <x:Null x:Key="Description" />
            </mxswa:ActivityReference.Properties>
          </mxswa:ActivityReference>
        </sco:Collection>
        <x:Boolean x:Key="ContainsElseBranch">False</x:Boolean>
      </mxswa:ActivityReference.Properties>
    </mxswa:ActivityReference>
  </mxswa:Workflow>
</Activity>
'@

$script:WorkflowActivities = 'Microsoft.Crm.Workflow, Version=9.0.0.0, Culture=neutral, PublicKeyToken=31bf3856ad364e35'

function script:XamlType([string] $Type) {
    "<mxswa:ReferenceLiteral x:TypeArguments=`"s:Type`" Value=`"$Type`" />"
}

function script:XamlEvaluate([string] $Operator, [string[]] $Parameters, [string] $Type, [string] $Result) {
    $list = if ($Parameters.Count) { ' ' + ($Parameters -join ', ') + ' ' } else { '  ' }
    @"
<mxswa:ActivityReference AssemblyQualifiedName="Microsoft.Crm.Workflow.Activities.EvaluateExpression, $script:WorkflowActivities" DisplayName="EvaluateExpression">
  <mxswa:ActivityReference.Arguments>
    <InArgument x:TypeArguments="x:String" x:Key="ExpressionOperator">$Operator</InArgument>
    <InArgument x:TypeArguments="s:Object[]" x:Key="Parameters">[New Object() {$list}]</InArgument>
    <InArgument x:TypeArguments="s:Type" x:Key="TargetType">$(XamlType $Type)</InArgument>
    <OutArgument x:TypeArguments="x:Object" x:Key="Result">[$Result]</OutArgument>
  </mxswa:ActivityReference.Arguments>
</mxswa:ActivityReference>
"@
}

function script:XamlGet([string] $Source, [string] $SourceEntity, [string] $Attribute, [string] $Type, [string] $Result) {
    @"
<mxswa:GetEntityProperty Attribute="$Attribute" Entity="[InputEntities(&quot;$Source&quot;)]" EntityName="$SourceEntity" Value="[$Result]">
  <mxswa:GetEntityProperty.TargetType>
    <InArgument x:TypeArguments="s:Type">$(XamlType $Type)</InArgument>
  </mxswa:GetEntityProperty.TargetType>
</mxswa:GetEntityProperty>
"@
}

function New-ErCalculatedFormula {
    <#
        Builds the XAML of a classic calculated column in the shape the maker portal produces: every operand is read
        with GetEntityProperty and wrapped in SelectFirstNonNull, then combined by binary operators left to right.
        Operands: @{ Attribute = 'x'; Entity = 'table' } for the row itself, or add Lookup = 'xrmt_parentid' for a
        column of the parent row (InputEntities key "related_<lookup>#<parent table>").
    #>
    param([string] $Entity, [string] $Attribute, [string] $Type, [string] $Operator, [object[]] $Operands)

    $step = 'SetAttributeValueStep1'
    $index = 0
    $variables = [Collections.Generic.List[string]]::new()
    $body = [Text.StringBuilder]::new()
    $values = foreach ($operand in $Operands) {
        $raw = "$($step)_$((++$index))"
        $value = "$($step)_$((++$index))"
        $variables.Add($raw); $variables.Add($value)
        $source = if ($operand['Lookup']) { "related_$($operand['Lookup'])#$($operand.Entity)" } else { 'primaryEntity' }
        [void]$body.AppendLine((XamlGet $source $operand.Entity $operand.Attribute $Type $raw))
        [void]$body.AppendLine((XamlEvaluate 'SelectFirstNonNull' @($raw) $Type $value))
        $value
    }
    $accumulator = $values[0]
    for ($i = 1; $i -lt $values.Count; $i++) {
        $result = "$($step)_$((++$index))"
        $variables.Add($result)
        [void]$body.AppendLine((XamlEvaluate $Operator @($accumulator, $values[$i]) $Type $result))
        $accumulator = $result
        if ($i -lt $values.Count - 1) {
            # An intermediate result becomes an operand, and every operand is a SelectFirstNonNull node.
            $wrapped = "$($step)_$((++$index))"
            $variables.Add($wrapped)
            [void]$body.AppendLine((XamlEvaluate 'SelectFirstNonNull' @($result) $Type $wrapped))
            $accumulator = $wrapped
        }
    }

    $sequence = [Text.StringBuilder]::new()
    [void]$sequence.AppendLine("<Sequence DisplayName=`"$step`">")
    [void]$sequence.AppendLine('<Sequence.Variables>')
    foreach ($variable in $variables) { [void]$sequence.AppendLine("<Variable x:TypeArguments=`"x:Object`" Name=`"$variable`" />") }
    [void]$sequence.AppendLine('</Sequence.Variables>')
    [void]$sequence.AppendLine("<Assign x:TypeArguments=`"mxs:Entity`" To=`"[CreatedEntities(&quot;primaryEntity#Temp&quot;)]`" Value=`"[New Entity(&quot;$Entity&quot;)]`" />")
    [void]$sequence.AppendLine("<Assign x:TypeArguments=`"s:Guid`" To=`"[CreatedEntities(&quot;primaryEntity#Temp&quot;).Id]`" Value=`"[InputEntities(&quot;primaryEntity&quot;).Id]`" />")
    [void]$sequence.Append($body.ToString())
    [void]$sequence.AppendLine(@"
<mxswa:SetEntityProperty Attribute="$Attribute" Entity="[CreatedEntities(&quot;primaryEntity#Temp&quot;)]" EntityName="$Entity" Value="[$accumulator]">
  <mxswa:SetEntityProperty.TargetType>
    <InArgument x:TypeArguments="s:Type">$(XamlType $Type)</InArgument>
  </mxswa:SetEntityProperty.TargetType>
</mxswa:SetEntityProperty>
<mcwc:SetAttributeValue DisplayName="$step" Entity="[CreatedEntities(&quot;primaryEntity#Temp&quot;)]" EntityName="$Entity" />
<Assign x:TypeArguments="mxs:Entity" To="[InputEntities(&quot;primaryEntity&quot;)]" Value="[CreatedEntities(&quot;primaryEntity#Temp&quot;)]" />
</Sequence>
"@)
    $script:XamlHeader + "`n" + $sequence.ToString() + $script:XamlFooter
}

#endregion

#region Schema definition

$conditionGrade = [ordered]@{
    '@odata.type' = 'Microsoft.Dynamics.CRM.OptionSetMetadata'
    Name          = 'xrmt_conditiongrade'
    DisplayName   = (Label 'Condition Grade')
    Description   = (Label 'Physical condition of an equipment item, shared by equipment and rental return inspections.')
    IsGlobal      = $true
    OptionSetType = 'Picklist'
    Options       = @(
        (Option 128810000 'New'), (Option 128810001 'Excellent'), (Option 128810002 'Good'),
        (Option 128810003 'Fair'), (Option 128810009 'Damaged')
    )
}

# Tables in dependency order. Primary is the primary-name column; Columns are created afterwards.
$tables = @(
    [ordered]@{
        Schema = 'xrmt_EquipmentCategory'; EntitySet = 'xrmt_equipmentcategories'; Ownership = 'OrganizationOwned'
        Display = 'Equipment Category'; Plural = 'Equipment Categories'
        Description = 'Hierarchy of equipment categories, up to three levels deep.'
        Primary = (Text 'xrmt_Name' 'Name' 'Category name. Not unique: the same name can appear under different parents.' 100 -Required -Primary)
        Columns = @(
            (Text 'xrmt_Code' 'Code' 'Unique category code, for example CAT-EXC-MINI. Alternate key.' 20 -Required)
            (Currency 'xrmt_DefaultDailyRate' 'Default Daily Rate' 'Suggested daily rate for equipment in this category.')
            (Memo 'xrmt_Description' 'Description' 'Longer description of the category.' 4000)
        )
    }
    [ordered]@{
        Schema = 'xrmt_Location'; EntitySet = 'xrmt_locations'; Ownership = 'OrganizationOwned'
        Display = 'Location'; Plural = 'Locations'
        Description = 'Depot, warehouse or partner yard where equipment is kept, picked up and returned.'
        Primary = (Text 'xrmt_Name' 'Name' 'Location name.' 100 -Required -Primary)
        Columns = @(
            (Text 'xrmt_Code' 'Code' 'Unique location code, for example LOC-AMS. Alternate key.' 10 -Required)
            (LocalChoice 'xrmt_LocationType' 'Location Type' 'Kind of location. Values are deliberately non-contiguous.' -Required -Options @(
                (Option 128810000 'Depot'), (Option 128810001 'Warehouse'), (Option 128810005 'Partner yard')))
            (WholeNumber 'xrmt_TimeZoneCode' 'Time Zone' 'Dataverse time zone code of the location.' -Min -1500 -Max 1500 -Format 'TimeZone')
            (DecimalNumber 'xrmt_Latitude' 'Latitude' 'Latitude in decimal degrees.' 6 -90 90)
            (DecimalNumber 'xrmt_Longitude' 'Longitude' 'Longitude in decimal degrees.' 6 -180 180)
            (WholeNumber 'xrmt_Capacity' 'Capacity' 'Number of equipment items the location can hold. Zero is allowed.' -Min 0 -Max 1000000)
            (Text 'xrmt_Email' 'Email' 'Contact email address of the location.' 100 -Format 'Email')
            (Text 'xrmt_Website' 'Website' 'Web page of the location.' 200 -Format 'Url')
        )
    }
    [ordered]@{
        Schema = 'xrmt_Tag'; EntitySet = 'xrmt_tags'; Ownership = 'OrganizationOwned'
        Display = 'Tag'; Plural = 'Tags'
        Description = 'Free-form label that can be attached to any number of equipment items.'
        Primary = (Text 'xrmt_Name' 'Name' 'Tag name. Alternate key, so names are unique case-insensitively.' 50 -Required -Primary)
        Columns = @(
            (Text 'xrmt_Color' 'Color' 'Display color as #RRGGBB.' 7)
        )
    }
    [ordered]@{
        Schema = 'xrmt_Equipment'; EntitySet = 'xrmt_equipments'; Ownership = 'UserOwned'
        Display = 'Equipment'; Plural = 'Equipment'
        Description = 'A rentable equipment item. Its display name deliberately matches the standard Facility/Equipment table.'
        Primary = (Text 'xrmt_Name' 'Name' 'Equipment name.' 200 -Required -Primary)
        Columns = @(
            (Text 'xrmt_AssetTag' 'Asset Tag' 'Unique asset tag painted on the item. Alternate key.' 20 -Required)
            (Text 'xrmt_SerialNumber' 'Serial Number' 'Manufacturer serial number. Not unique.' 50)
            (GlobalChoice 'xrmt_Condition' 'Condition' 'Current physical condition.' 'xrmt_conditiongrade' -Required)
            (LocalChoice 'xrmt_Requirements' 'Requirements' 'Conditions that apply when renting the item.' -Multiple -Options @(
                (Option 128810000 'Operator licence'), (Option 128810001 'Outdoor only'),
                (Option 128810002 'Requires power'), (Option 128810003 'Heavy transport')))
            (DateColumn 'xrmt_PurchaseDate' 'Purchase Date' 'Date the item was purchased.' DateOnly)
            (DateColumn 'xrmt_NextServiceOn' 'Next Service On' 'Scheduled service time in the workshop''s local time, independent of the user''s time zone.' TimeZoneIndependent)
            (Currency 'xrmt_PurchasePrice' 'Purchase Price' 'Price paid for the item.')
            (Currency 'xrmt_DailyRate' 'Daily Rate' 'Standard daily rental rate.' -Required)
            (DecimalNumber 'xrmt_WeightKg' 'Weight (kg)' 'Weight in kilograms.' 2 0 1000000)
            (WholeNumber 'xrmt_MeterHours' 'Meter Hours' 'Engine or operating hours on the meter.' -Min 0)
            (YesNo 'xrmt_IsSerialized' 'Serialized' 'Whether each unit is tracked individually, so rental lines have a quantity of one.')
        )
    }
    [ordered]@{
        Schema = 'xrmt_Rental'; EntitySet = 'xrmt_rentals'; Ownership = 'UserOwned'
        Display = 'Rental'; Plural = 'Rentals'
        Description = 'Rental agreement with an account or contact customer.'
        Primary = (Text 'xrmt_RentalNumber' 'Rental Number' 'Rental number, for example R-000001. Alternate key; supplied by the application, not autonumbered.' 20 -Required -Primary)
        Columns = @(
            (DateColumn 'xrmt_PickupOn' 'Pickup On' 'When the customer picks up the equipment.' UserLocal -Required)
            (DateColumn 'xrmt_DueOn' 'Due On' 'When the equipment is due back.' UserLocal -Required)
            (DateColumn 'xrmt_ReturnedOn' 'Returned On' 'When the equipment was returned. Empty while on rent.' UserLocal)
            (LocalChoice 'xrmt_Channel' 'Channel' 'How the rental was booked.' -Options @(
                (Option 128810000 'Web'), (Option 128810001 'Phone'), (Option 128810002 'Walk-in'), (Option 128810003 'Partner')))
            (Currency 'xrmt_TotalAmount' 'Total Amount' 'Sum of the line totals, stored when the rental is saved.')
            (YesNo 'xrmt_DepositPaid' 'Deposit Paid' 'Whether the customer paid a deposit.')
            (Memo 'xrmt_Notes' 'Notes' 'Free-text notes.' 10000)
        )
    }
    [ordered]@{
        Schema = 'xrmt_RentalLine'; EntitySet = 'xrmt_rentallines'; Ownership = 'UserOwned'
        Display = 'Rental Line'; Plural = 'Rental Lines'
        Description = 'One equipment item on a rental.'
        Primary = (Text 'xrmt_Name' 'Name' 'Line name: rental number and line number, for example R-000001/1.' 100 -Required -Primary)
        Columns = @(
            (WholeNumber 'xrmt_LineNumber' 'Line Number' 'Position of the line on its rental. Part of the alternate key with the rental.' -Min 1 -Max 10000 -Required)
            (WholeNumber 'xrmt_Quantity' 'Quantity' 'Number of units. One for serialized equipment.' -Min 1 -Max 10000 -Required)
            (Currency 'xrmt_DailyRate' 'Daily Rate' 'Daily rate agreed at booking; may differ from the equipment rate.' -Required)
            (GlobalChoice 'xrmt_ReturnCondition' 'Return Condition' 'Condition recorded when the equipment came back.' 'xrmt_conditiongrade')
        )
    }
)

$relationships = @(
    (OneToMany 'xrmt_equipmentcategory_parent' 'xrmt_equipmentcategory' 'xrmt_equipmentcategory' 'xrmt_ParentCategoryId' 'Parent Category' 'Parent in the category hierarchy. Empty for root categories.' Referential -Hierarchical)
    (OneToMany 'xrmt_equipmentcategory_equipment' 'xrmt_equipmentcategory' 'xrmt_equipment' 'xrmt_CategoryId' 'Category' 'Category of the equipment.' Restrict -Required)
    (OneToMany 'xrmt_location_equipment_home' 'xrmt_location' 'xrmt_equipment' 'xrmt_HomeLocationId' 'Home Location' 'Location where the equipment is normally kept.' Referential)
    (OneToMany 'xrmt_contact_rental_sitecontact' 'contact' 'xrmt_rental' 'xrmt_SiteContactId' 'Site Contact' 'Person to contact on site.' Referential)
    (OneToMany 'xrmt_location_rental_pickup' 'xrmt_location' 'xrmt_rental' 'xrmt_PickupLocationId' 'Pickup Location' 'Where the equipment is picked up.' Restrict -Required)
    (OneToMany 'xrmt_location_rental_return' 'xrmt_location' 'xrmt_rental' 'xrmt_ReturnLocationId' 'Return Location' 'Where the equipment was returned, when different from pickup.' Referential)
    (OneToMany 'xrmt_rental_rentalline' 'xrmt_rental' 'xrmt_rentalline' 'xrmt_RentalId' 'Rental' 'Rental the line belongs to.' Parental -Required)
    (OneToMany 'xrmt_equipment_rentalline' 'xrmt_equipment' 'xrmt_rentalline' 'xrmt_EquipmentId' 'Equipment' 'Equipment rented on this line.' Restrict -Required)
)

$customer = [ordered]@{
    Lookup                = [ordered]@{
        '@odata.type' = 'Microsoft.Dynamics.CRM.ComplexLookupAttributeMetadata'
        SchemaName    = 'xrmt_CustomerId'
        DisplayName   = (Label 'Customer')
        Description   = (Label 'Account or contact renting the equipment.')
        RequiredLevel = (Requirement $true)
    }
    OneToManyRelationships = @(
        (OneToMany 'xrmt_account_rental_customer' 'account' 'xrmt_rental' $null $null $null Restrict -NoLookup)
        (OneToMany 'xrmt_contact_rental_customer' 'contact' 'xrmt_rental' $null $null $null Restrict -NoLookup)
    )
}
# Action parameters are complex types, not the entity types used by RelationshipDefinitions.
foreach ($relationship in $customer.OneToManyRelationships) { $relationship['@odata.type'] = 'Microsoft.Dynamics.CRM.ComplexOneToManyRelationshipMetadata' }

$manyToMany = [ordered]@{
    '@odata.type'                       = 'Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata'
    SchemaName                          = 'xrmt_equipment_tag'
    IntersectEntityName                 = 'xrmt_equipment_tag'
    Entity1LogicalName                  = 'xrmt_equipment'
    Entity2LogicalName                  = 'xrmt_tag'
    Entity1AssociatedMenuConfiguration  = [ordered]@{ Behavior = 'UseCollectionName'; Group = 'Details'; Order = 10000 }
    Entity2AssociatedMenuConfiguration  = [ordered]@{ Behavior = 'UseCollectionName'; Group = 'Details'; Order = 10000 }
}

$calculated = @(
    [ordered]@{
        Entity = 'xrmt_rentalline'
        Column = (Column Integer 'xrmt_Days' 'Days' 'Calculated: calendar days between pickup and due date of the rental.' -Properties @{ MinValue = -2147483648; MaxValue = 2147483647; Format = 'None'; SourceType = 1 })
        Formula = @{ Type = 'x:Int32'; Operator = 'DiffInDays'; Operands = @(
                @{ Entity = 'xrmt_rental'; Lookup = 'xrmt_rentalid'; Attribute = 'xrmt_pickupon' }
                @{ Entity = 'xrmt_rental'; Lookup = 'xrmt_rentalid'; Attribute = 'xrmt_dueon' }) }
    }
    [ordered]@{
        Entity = 'xrmt_rentalline'
        Column = (Column Money 'xrmt_LineTotal' 'Line Total' 'Calculated: quantity x daily rate x days.' -Properties @{ PrecisionSource = 2; MinValue = -922337203685477; MaxValue = 922337203685477; SourceType = 1 })
        Formula = @{ Type = 'mxs:Money'; Operator = 'Multiply'; Operands = @(
                @{ Entity = 'xrmt_rentalline'; Attribute = 'xrmt_quantity' }
                @{ Entity = 'xrmt_rentalline'; Attribute = 'xrmt_dailyrate' }
                @{ Entity = 'xrmt_rentalline'; Attribute = 'xrmt_days' }) }
    }
)

# Status reasons: the two defaults are relabelled, the others are added with explicit values.
$statusReasons = @(
    @{ Entity = 'xrmt_equipment'; Relabel = @{ 1 = 'Available'; 2 = 'Retired' }; Insert = @(
            @{ Value = 128810000; Label = 'On rent'; State = 0 }, @{ Value = 128810001; Label = 'In maintenance'; State = 0 }) }
    @{ Entity = 'xrmt_rental'; Relabel = @{ 1 = 'Draft'; 2 = 'Returned' }; Insert = @(
            @{ Value = 128810000; Label = 'Reserved'; State = 0 }, @{ Value = 128810001; Label = 'On rent'; State = 0 },
            @{ Value = 128810002; Label = 'Cancelled'; State = 1 }) }
)

$accountColumns = @(
    (LocalChoice 'xrmt_CustomerTier' 'Customer Tier' 'Equipment Rental loyalty tier.' -Options @(
        (Option 128810000 'Bronze'), (Option 128810001 'Silver'), (Option 128810002 'Gold')))
    (Text 'xrmt_Region' 'Rental Region' 'Sales region used by Equipment Rental.' 100)
)

$keys = @(
    @{ Entity = 'xrmt_equipmentcategory'; Schema = 'xrmt_code_key'; Display = 'Code'; Attributes = @('xrmt_code') }
    @{ Entity = 'xrmt_location'; Schema = 'xrmt_code_key'; Display = 'Code'; Attributes = @('xrmt_code') }
    @{ Entity = 'xrmt_tag'; Schema = 'xrmt_name_key'; Display = 'Name'; Attributes = @('xrmt_name') }
    @{ Entity = 'xrmt_equipment'; Schema = 'xrmt_assettag_key'; Display = 'Asset Tag'; Attributes = @('xrmt_assettag') }
    @{ Entity = 'xrmt_rental'; Schema = 'xrmt_rentalnumber_key'; Display = 'Rental Number'; Attributes = @('xrmt_rentalnumber') }
    @{ Entity = 'xrmt_rentalline'; Schema = 'xrmt_rental_line_key'; Display = 'Rental and Line Number'; Attributes = @('xrmt_rentalid', 'xrmt_linenumber') }
)

# Type 100000003 = JSON.
$stampDefinition = [ordered]@{
    schemaname  = 'xrmt_FixtureStamp'
    displayname = 'Equipment Rental Fixture Stamp'
    description = 'Written by the Equipment Rental provisioning scripts: which dataset is provisioned and whether provisioning completed and was verified. Read-only tests fail closed unless the stamp is complete. Do not edit.'
    type        = 100000003
}

#endregion

#region Execution

$targetParameters = @{ EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $targetParameters.OrganizationId = $OrganizationId }
$target = Connect-EquipmentRentalTarget @targetParameters
$publisherId = Assert-EquipmentRentalPublisher $target
Write-Host "Target: $($target.FriendlyName) ($($target.Url), organization $($target.OrganizationId))"

$cmdlet = $PSCmdlet
$created = [Collections.Generic.List[string]]::new()
function Invoke-Create([string] $What, [scriptblock] $Action) {
    if ($cmdlet.ShouldProcess("$($target.Url) [$SolutionUniqueName]", "Create $What")) {
        & $Action
        $created.Add($What)
        Write-Host "  created $What"
    }
}

$solution = Get-EquipmentRentalSolution $target $SolutionUniqueName
if (-not $solution) {
    Invoke-Create "solution $SolutionUniqueName" {
        Invoke-ErWebApi $target 'solutions' -Method POST -Body ([ordered]@{
                uniquename             = $SolutionUniqueName
                friendlyname           = 'Equipment Rental'
                description            = 'Equipment Rental reference application for Xrm Tools: schema for deterministic integration tests, documentation and demos.'
                version                = '1.0.0.0'
                'publisherid@odata.bind' = "/publishers($publisherId)"
            }) | Out-Null
    }
}
elseif ($solution.ismanaged -or [guid]$solution._publisherid_value -ne $publisherId) {
    throw "Solution $SolutionUniqueName exists but is managed or belongs to another publisher."
}

$globalOptionSets = @((Invoke-ErWebApi $target 'GlobalOptionSetDefinitions?$select=Name').value | ForEach-Object { $_.Name })
if ('xrmt_conditiongrade' -notin $globalOptionSets) {
    Invoke-Create 'global choice xrmt_conditiongrade' { Invoke-ErWebApi $target 'GlobalOptionSetDefinitions' -Method POST -Body $conditionGrade -SolutionUniqueName $SolutionUniqueName | Out-Null }
}

$globalIds = @{}
foreach ($column in @($tables | ForEach-Object { $_.Columns })) {
    if ($column.Contains('GlobalOptionSet@odata.bind') -and $column['GlobalOptionSet@odata.bind'] -match '^\{global:(.+)\}$') {
        $name = $Matches[1]
        if (-not $globalIds.ContainsKey($name)) {
            # Read by name: a list read straight after creation can miss the new option set.
            $globalIds[$name] = if ($WhatIfPreference -and $name -notin $globalOptionSets) { '00000000-0000-0000-0000-000000000000' }
            else { (Invoke-ErWebApi $target "GlobalOptionSetDefinitions(Name='$name')?`$select=MetadataId").MetadataId }
        }
        $column['GlobalOptionSet@odata.bind'] = "/GlobalOptionSetDefinitions($($globalIds[$name]))"
    }
}

function Test-Entity([string] $LogicalName) {
    @((Invoke-ErWebApi $target "EntityDefinitions?`$select=LogicalName&`$filter=LogicalName eq '$LogicalName'").value).Count -gt 0
}
function Get-AttributeNames([string] $Entity) {
    @((Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$Entity')/Attributes?`$select=LogicalName").value | ForEach-Object { $_.LogicalName })
}

foreach ($table in $tables) {
    $logical = $table.Schema.ToLowerInvariant()
    if (-not (Test-Entity $logical)) {
        Invoke-Create "table $logical" {
            Invoke-ErWebApi $target 'EntityDefinitions' -Method POST -SolutionUniqueName $SolutionUniqueName -Body ([ordered]@{
                    '@odata.type'         = 'Microsoft.Dynamics.CRM.EntityMetadata'
                    SchemaName            = $table.Schema
                    EntitySetName         = $table.EntitySet
                    DisplayName           = (Label $table.Display)
                    DisplayCollectionName = (Label $table.Plural)
                    Description           = (Label $table.Description)
                    OwnershipType         = $table.Ownership
                    IsActivity            = $false
                    HasActivities         = $false
                    HasNotes              = $false
                    Attributes            = @($table.Primary)
                }) | Out-Null
        }
    }
}

foreach ($table in $tables) {
    $logical = $table.Schema.ToLowerInvariant()
    if (-not (Test-Entity $logical)) { continue }
    $existing = Get-AttributeNames $logical
    foreach ($column in $table.Columns) {
        if ($column.SchemaName.ToLowerInvariant() -notin $existing) {
            Invoke-Create "column $logical.$($column.SchemaName.ToLowerInvariant())" {
                Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$logical')/Attributes" -Method POST -Body $column -SolutionUniqueName $SolutionUniqueName | Out-Null
            }
        }
    }
}

# CreateEntity ignores MaxLength and RequiredLevel of the primary-name column (it is created as optional with 850
# characters), so both are applied with an attribute update afterwards.
foreach ($table in $tables) {
    $logical = $table.Schema.ToLowerInvariant()
    if (-not (Test-Entity $logical)) { continue }
    $primaryName = $table.Primary.SchemaName.ToLowerInvariant()
    $uri = "EntityDefinitions(LogicalName='$logical')/Attributes(LogicalName='$primaryName')/Microsoft.Dynamics.CRM.StringAttributeMetadata"
    $attribute = Invoke-ErWebApi $target $uri
    $expectedLength = $table.Primary.MaxLength
    $expectedLevel = $table.Primary.RequiredLevel.Value
    if ($attribute.MaxLength -eq $expectedLength -and $attribute.RequiredLevel.Value -eq $expectedLevel) { continue }
    $what = "primary column $logical.$primaryName (MaxLength $($attribute.MaxLength) -> $expectedLength, $($attribute.RequiredLevel.Value) -> $expectedLevel)"
    if ($cmdlet.ShouldProcess("$($target.Url) [$SolutionUniqueName]", "Update $what")) {
        $definition = [ordered]@{ '@odata.type' = 'Microsoft.Dynamics.CRM.StringAttributeMetadata' }
        foreach ($property in $attribute.PSObject.Properties) { if (-not $property.Name.StartsWith('@odata.')) { $definition[$property.Name] = $property.Value } }
        $definition.MaxLength = $expectedLength
        $definition.RequiredLevel.Value = $expectedLevel
        Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$logical')/Attributes(LogicalName='$primaryName')" -Method PUT -Body $definition -Headers @{ 'MSCRM.MergeLabels' = 'true' } | Out-Null
        $created.Add("updated $what")
        Write-Host "  updated $what"
    }
}

function Test-Relationship([string] $SchemaName) {
    @((Invoke-ErWebApi $target "RelationshipDefinitions?`$select=SchemaName&`$filter=SchemaName eq '$SchemaName'").value).Count -gt 0
}

foreach ($relationship in $relationships) {
    if (-not (Test-Relationship $relationship.SchemaName)) {
        Invoke-Create "relationship $($relationship.SchemaName)" {
            Invoke-ErWebApi $target 'RelationshipDefinitions' -Method POST -Body $relationship -SolutionUniqueName $SolutionUniqueName | Out-Null
        }
    }
}

if (-not (Test-Relationship 'xrmt_account_rental_customer')) {
    Invoke-Create 'customer lookup xrmt_rental.xrmt_customerid' {
        $body = [ordered]@{ Lookup = $customer.Lookup; OneToManyRelationships = $customer.OneToManyRelationships; SolutionUniqueName = $SolutionUniqueName }
        Invoke-ErWebApi $target 'CreateCustomerRelationships' -Method POST -Body $body | Out-Null
    }
}

if (-not (Test-Relationship $manyToMany.SchemaName)) {
    Invoke-Create "relationship $($manyToMany.SchemaName) (N:N)" {
        Invoke-ErWebApi $target 'RelationshipDefinitions' -Method POST -Body $manyToMany -SolutionUniqueName $SolutionUniqueName | Out-Null
    }
}

foreach ($item in $calculated) {
    if (-not (Test-Entity $item.Entity)) { continue }
    $name = $item.Column.SchemaName.ToLowerInvariant()
    if ($name -notin (Get-AttributeNames $item.Entity)) {
        Invoke-Create "calculated column $($item.Entity).$name" {
            $column = [ordered]@{}
            foreach ($key in $item.Column.Keys) { $column[$key] = $item.Column[$key] }
            $column.FormulaDefinition = New-ErCalculatedFormula -Entity $item.Entity -Attribute $name -Type $item.Formula.Type -Operator $item.Formula.Operator -Operands $item.Formula.Operands
            Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$($item.Entity)')/Attributes" -Method POST -Body $column -SolutionUniqueName $SolutionUniqueName | Out-Null
        }
    }
}

foreach ($status in $statusReasons) {
    if (-not (Test-Entity $status.Entity)) { continue }
    $options = (Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$($status.Entity)')/Attributes(LogicalName='statuscode')/Microsoft.Dynamics.CRM.StatusAttributeMetadata?`$select=LogicalName&`$expand=OptionSet").OptionSet.Options
    foreach ($value in $status.Relabel.Keys) {
        $option = $options | Where-Object Value -EQ $value
        if ($option.Label.UserLocalizedLabel.Label -ne $status.Relabel[$value]) {
            Invoke-Create "status reason label $($status.Entity) $value '$($status.Relabel[$value])'" {
                Invoke-ErWebApi $target 'UpdateOptionValue' -Method POST -Body ([ordered]@{
                        EntityLogicalName = $status.Entity; AttributeLogicalName = 'statuscode'; Value = $value
                        Label = (Label $status.Relabel[$value]); MergeLabels = $true; SolutionUniqueName = $SolutionUniqueName
                    }) | Out-Null
            }
        }
    }
    foreach ($insert in $status.Insert) {
        if (-not ($options | Where-Object Value -EQ $insert.Value)) {
            Invoke-Create "status reason $($status.Entity) $($insert.Value) '$($insert.Label)'" {
                Invoke-ErWebApi $target 'InsertStatusValue' -Method POST -Body ([ordered]@{
                        EntityLogicalName = $status.Entity; AttributeLogicalName = 'statuscode'; Value = $insert.Value
                        Label = (Label $insert.Label); StateCode = $insert.State; SolutionUniqueName = $SolutionUniqueName
                    }) | Out-Null
            }
        }
    }
}

$accountAttributes = Get-AttributeNames 'account'
foreach ($column in $accountColumns) {
    if ($column.SchemaName.ToLowerInvariant() -notin $accountAttributes) {
        Invoke-Create "column account.$($column.SchemaName.ToLowerInvariant())" {
            Invoke-ErWebApi $target "EntityDefinitions(LogicalName='account')/Attributes" -Method POST -Body $column -SolutionUniqueName $SolutionUniqueName | Out-Null
        }
    }
}

# Fixture stamp (design: Generation -> streaming apply, step 5). Only the definition is part of the solution; the
# provisioning scripts write the value, which stays outside solution source.
$stampDefinitions = @((Invoke-ErWebApi $target "environmentvariabledefinitions?`$select=environmentvariabledefinitionid&`$filter=schemaname eq '$($stampDefinition.schemaname)'").value)
if (-not $stampDefinitions) {
    Invoke-Create "environment variable $($stampDefinition.schemaname)" {
        Invoke-ErWebApi $target 'environmentvariabledefinitions' -Method POST -Body $stampDefinition -SolutionUniqueName $SolutionUniqueName | Out-Null
    }
}

if ($created.Count -and $PSCmdlet.ShouldProcess($target.Url, 'Publish Equipment Rental customizations')) {
    $entities = (@($tables | ForEach-Object { "<entity>$($_.Schema.ToLowerInvariant())</entity>" }) + '<entity>account</entity>' + '<entity>contact</entity>') -join ''
    Invoke-ErWebApi $target 'PublishXml' -Method POST -Body @{ ParameterXml = "<importexportxml><entities>$entities</entities><optionsets><optionset>xrmt_conditiongrade</optionset></optionsets></importexportxml>" } | Out-Null
    Write-Host '  published customizations'
}

foreach ($key in $keys) {
    if (-not (Test-Entity $key.Entity)) { continue }
    $existing = @((Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$($key.Entity)')/Keys?`$select=SchemaName").value | ForEach-Object { $_.SchemaName })
    if ($key.Schema -notin $existing) {
        Invoke-Create "alternate key $($key.Entity).$($key.Schema)" {
            Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$($key.Entity)')/Keys" -Method POST -SolutionUniqueName $SolutionUniqueName -Body ([ordered]@{
                    SchemaName    = $key.Schema
                    DisplayName   = (Label $key.Display)
                    KeyAttributes = $key.Attributes
                }) | Out-Null
        }
    }
}

if (-not $WhatIfPreference) {
    $deadline = [DateTime]::UtcNow.AddMinutes(30)
    do {
        $states = foreach ($key in $keys) {
            if (-not (Test-Entity $key.Entity)) { continue }
            $found = @((Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$($key.Entity)')/Keys?`$select=SchemaName,EntityKeyIndexStatus").value | Where-Object SchemaName -EQ $key.Schema)
            [pscustomobject]@{ Key = "$($key.Entity).$($key.Schema)"; Status = if ($found) { $found[0].EntityKeyIndexStatus } else { 'Missing' } }
        }
        # A key created moments ago can be missing from metadata reads for a while; treat it as pending.
        $failed = @($states | Where-Object Status -EQ 'Failed')
        if ($failed) { throw "Alternate key index creation failed: $(($failed | ForEach-Object { "$($_.Key)=$($_.Status)" }) -join ', ')" }
        $pending = @($states | Where-Object Status -NE 'Active')
        if (-not $pending) { break }
        Write-Host "  waiting for key indexes: $(($pending | ForEach-Object { "$($_.Key)=$($_.Status)" }) -join ', ')"
        Start-Sleep -Seconds 15
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($pending) { throw 'Alternate key indexes did not become Active within 30 minutes.' }
    Write-Host "All $(@($states).Count) alternate key indexes are Active."
}

Write-Host "Created or updated $($created.Count) component(s)."
#endregion
