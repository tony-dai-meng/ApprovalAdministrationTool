using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using ApprovalAdministrationTool.Models;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace ApprovalAdministrationTool.Services
{
    /// <summary>All Dataverse reads for the approvals grid. It contains no UI code, so call it from inside WorkAsync.</summary>
    internal class ApprovalService
    {
        private readonly IOrganizationService service;

        public ApprovalService(IOrganizationService service) => this.service = service ?? throw new ArgumentNullException(nameof(service));

        /// <summary>
        /// Retrieves every approval (all pages, newest first) as a table with one column per <see cref="ApprovalColumns.All"/>
        /// entry that exists in the connected environment, named by logical name and captioned with the display name; the
        /// ID column holds the record Guid. Columns in <see cref="ApprovalColumnValues.WithFriendlyValues"/> hold the stored
        /// value (a choice's number, a lookup's ID) with the friendly value in a column named logical name +
        /// <see cref="ApprovalColumnValues.FriendlySuffix"/>; other columns hold display text. Also calculates Currently With
        /// from the active approval requests. <paramref name="filterXml"/> is the &lt;filter&gt; (null or empty for none).
        /// </summary>
        public ApprovalLoadResult GetApprovals(string filterXml)
        {
            var metadata = ((RetrieveEntityResponse)service.Execute(new RetrieveEntityRequest { LogicalName = ApprovalColumns.EntityName, EntityFilters = EntityFilters.Attributes }))
                .EntityMetadata.Attributes.ToDictionary(attribute => attribute.LogicalName);
            var columns = ApprovalColumns.All.Concat(ApprovalColumns.Hidden).Where(column => metadata.ContainsKey(column) || ApprovalColumns.Calculated.ContainsKey(column)).ToList();
            var optionLabels = columns.Where(metadata.ContainsKey).Select(column => (column, labels: OptionLabels(metadata[column]))).Where(c => c.labels.Count > 0).ToDictionary(c => c.column, c => c.labels);
            var table = CreateTable(columns, metadata, optionLabels);
            var currentApprovers = columns.Contains(ApprovalColumns.CurrentlyWith) ? GetCurrentApprovers() : new Dictionary<Guid, List<EntityReference>>();

            var prefix = ApprovalQuery.Prefix(columns.Where(column => !ApprovalColumns.Calculated.ContainsKey(column)));
            var fetchXml = ApprovalQuery.Compose(prefix, filterXml, ApprovalQuery.Suffix);
            EntityCollection page = null;
            for (var pageNumber = 1; pageNumber == 1 || page.MoreRecords; pageNumber++)
            {
                page = service.RetrieveMultiple(new FetchExpression(ApprovalQuery.ForPage(fetchXml, pageNumber, 5000, page?.PagingCookie)));
                foreach (var approval in page.Entities) AddRow(table, columns, approval, optionLabels, currentApprovers);
            }

            return new ApprovalLoadResult(table, prefix, ApprovalQuery.Suffix, metadata.Keys.ToList());
        }

        /// <summary>
        /// Who each approval is currently waiting on: the owners of its active approval requests (one per assigned approver).
        /// A request stops being active once answered or reassigned, but not when its approval is cancelled, so only
        /// requests of open approvals count; for a sequential approval only its current step (<see cref="ApprovalSteps"/>).
        /// Keyed by approval ID; names sorted, each person once.
        /// </summary>
        private Dictionary<Guid, List<EntityReference>> GetCurrentApprovers()
        {
            const string ApprovalLookup = "msdyn_flow_approvalrequest_approval";
            var query = Xrm.Query("msdyn_flow_approvalrequest", new ColumnSet(ApprovalLookup, "ownerid"), ("statecode", 0)); // Active
            ApprovalSteps.LinkOpenApproval(query, ApprovalLookup);
            query.LinkEntities[query.LinkEntities.Count - 1].Columns.AddColumn(ApprovalColumns.ModelType);

            // "Custom responses - Wait for all responses" keeps answered requests active, so leave out who has responded.
            var responded = GetCustomWaitForAllResponders();
            var approvers = new Dictionary<Guid, List<EntityReference>>();
            foreach (var request in service.RetrieveAll(query))
            {
                var (approval, owner) = (request.Get<EntityReference>(ApprovalLookup), request.Owner());
                if (approval == null || owner == null || !ApprovalSteps.IsCurrent(request)) continue;
                if (string.Equals(request.Aliased<string>("approval." + ApprovalColumns.ModelType), ApprovalColumns.CustomWaitForAllModelType, StringComparison.OrdinalIgnoreCase)
                    && responded.Contains(Tuple.Create(approval.Id, request.Get<int?>(ApprovalSteps.RequestStep) ?? 0, owner.Id))) continue;
                if (!approvers.TryGetValue(approval.Id, out var list)) approvers[approval.Id] = list = new List<EntityReference>();
                if (list.All(existing => existing.Id != owner.Id)) list.Add(owner);
            }

            foreach (var list in approvers.Values) list.Sort((a, b) => string.Compare(a.Name ?? a.Id.ToString(), b.Name ?? b.Id.ToString(), StringComparison.CurrentCultureIgnoreCase));
            return approvers;
        }

        /// <summary>(approval, step, responder) for each response to an open "Custom responses - Wait for all responses" approval.</summary>
        private HashSet<Tuple<Guid, int, Guid>> GetCustomWaitForAllResponders()
        {
            const string ApprovalLookup = "msdyn_flow_approvalresponse_approval", Step = "msdyn_flow_approvalresponse_stepnumber";
            var query = Xrm.Query("msdyn_flow_approvalresponse", new ColumnSet(ApprovalLookup, Step, "ownerid"));
            var link = query.AddLink(ApprovalColumns.EntityName, ApprovalLookup, ApprovalColumns.Id);
            link.LinkCriteria.AddCondition("statecode", ConditionOperator.Equal, 0); // Active
            link.LinkCriteria.AddCondition(ApprovalColumns.ModelType, ConditionOperator.Equal, ApprovalColumns.CustomWaitForAllModelType);
            return new HashSet<Tuple<Guid, int, Guid>>(service.RetrieveAll(query)
                .Where(response => response.Get<EntityReference>(ApprovalLookup) != null && response.Get<EntityReference>("ownerid") != null)
                .Select(response => Tuple.Create(response.Get<EntityReference>(ApprovalLookup).Id, response.Get<int?>(Step) ?? 0, response.Get<EntityReference>("ownerid").Id)));
        }

        /// <summary>
        /// The label of each option of a choice column (keyed by its stored number) or a Yes/No column (1 = Yes, 0 = No),
        /// in the user's language; empty for other columns.
        /// </summary>
        private static Dictionary<int, string> OptionLabels(AttributeMetadata attribute)
        {
            var options = attribute is EnumAttributeMetadata choice && choice.OptionSet?.Options != null ? choice.OptionSet.Options.ToList()
                : attribute is BooleanAttributeMetadata yesNo && yesNo.OptionSet != null ? new List<OptionMetadata> { yesNo.OptionSet.TrueOption, yesNo.OptionSet.FalseOption }
                : new List<OptionMetadata>();
            var labels = new Dictionary<int, string>();
            foreach (var option in options.Where(option => option?.Value != null))
                if (LabelText(option.Label) is string label) labels[option.Value.Value] = label;
            return labels;
        }

        /// <summary>A metadata label's text in the user's language (or the first language available), or null.</summary>
        private static string LabelText(Label label) =>
            (label?.UserLocalizedLabel?.Label ?? label?.LocalizedLabels?.FirstOrDefault()?.Label) is string text && !string.IsNullOrWhiteSpace(text) ? text : null;

        private static DataTable CreateTable(IEnumerable<string> columns, Dictionary<string, AttributeMetadata> metadata, Dictionary<string, Dictionary<int, string>> optionLabels)
        {
            var table = new DataTable(ApprovalColumns.EntityName);
            foreach (var logicalName in columns)
            {
                var caption = metadata.TryGetValue(logicalName, out var attribute) ? LabelText(attribute.DisplayName) ?? logicalName : ApprovalColumns.Calculated[logicalName];
                var column = table.Columns.Add(logicalName, logicalName == ApprovalColumns.Id ? typeof(Guid) : typeof(string));
                column.Caption = caption;

                // Label => stored value for choice and Yes/No columns, so the grid can turn its filters into FetchXML.
                if (optionLabels.TryGetValue(logicalName, out var labels))
                    column.ExtendedProperties[ApprovalColumnValues.OptionValuesProperty] = labels.GroupBy(option => option.Value).ToDictionary(group => group.Key, group => group.First().Key.ToString());
                if (ApprovalColumnValues.WithFriendlyValues.Contains(logicalName)) table.Columns.Add(logicalName + ApprovalColumnValues.FriendlySuffix, typeof(string)).Caption = caption;
            }

            return table;
        }

        private static void AddRow(DataTable table, IEnumerable<string> columns, Entity approval, Dictionary<string, Dictionary<int, string>> optionLabels, Dictionary<Guid, List<EntityReference>> currentApprovers)
        {
            var row = table.NewRow();
            foreach (var logicalName in columns)
            {
                var friendly = logicalName + ApprovalColumnValues.FriendlySuffix;
                if (logicalName == ApprovalColumns.Id) row[logicalName] = approval.Id;
                else if (logicalName == ApprovalColumns.CurrentlyWith)
                {
                    // Stored: the approvers' IDs; friendly: their names. Empty when the approval is not waiting on anyone.
                    // N/A for "Approve/Reject - Everyone must approve": who has answered is shown in the action windows.
                    if (!currentApprovers.TryGetValue(approval.Id, out var approvers) || approvers.Count == 0) continue;
                    var notApplicable = ApprovalColumns.NotApplicableModelTypes.Contains(approval.Get<string>(ApprovalColumns.ModelType) ?? string.Empty);
                    row[logicalName] = notApplicable ? ApprovalColumns.NotApplicable : string.Join("; ", approvers.Select(approver => approver.Id.ToString()));
                    row[friendly] = notApplicable ? ApprovalColumns.NotApplicable : string.Join("; ", approvers.Select(approver => approver.Name ?? approver.Id.ToString()));
                }
                else if (ApprovalColumnValues.WithFriendlyValues.Contains(logicalName))
                {
                    var stored = GetStoredText(approval, logicalName);
                    row[logicalName] = (object)stored ?? DBNull.Value;
                    row[friendly] = (object)(stored != null && ApprovalColumnValues.FriendlyNames.TryGetValue(logicalName, out var names) && names.TryGetValue(stored, out var name)
                        ? name : GetDisplayText(approval, logicalName, optionLabels)) ?? DBNull.Value;
                }
                else row[logicalName] = (object)GetDisplayText(approval, logicalName, optionLabels) ?? DBNull.Value;
            }

            table.Rows.Add(row);
        }

        /// <summary>The value as stored in Dataverse: a choice's number, a lookup's record ID, otherwise the value as text.</summary>
        private static string GetStoredText(Entity entity, string logicalName) => !entity.Attributes.TryGetValue(logicalName, out var value) || value == null ? null : Text(value, reference => reference.Id.ToString());

        private static string Text(object value, Func<EntityReference, string> reference) =>
            value is OptionSetValue option ? option.Value.ToString() : value is EntityReference lookup ? reference(lookup) : value is Money money ? money.Value.ToString() : value.ToString();

        /// <summary>
        /// Display text: for choice and Yes/No columns, the option's label from the column's metadata; otherwise (or if the
        /// metadata has no label for the value) the formatted value Dataverse sends; otherwise the raw value as text.
        /// </summary>
        private static string GetDisplayText(Entity entity, string logicalName, Dictionary<string, Dictionary<int, string>> optionLabels)
        {
            var formatted = entity.FormattedValues.TryGetValue(logicalName, out var text) ? text : null;
            if (!entity.Attributes.TryGetValue(logicalName, out var value) || value == null) return formatted;
            var optionValue = value is OptionSetValue option ? option.Value : value is bool yes ? (yes ? 1 : 0) : (int?)null;
            return optionValue.HasValue && optionLabels.TryGetValue(logicalName, out var labels) && labels.TryGetValue(optionValue.Value, out var label) ? label
                : formatted ?? Text(value, reference => reference.Name ?? reference.Id.ToString());
        }
    }
}
