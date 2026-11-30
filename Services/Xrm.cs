using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace ApprovalAdministrationTool.Services
{
    /// <summary>Small helpers shared by the services.</summary>
    internal static class Xrm
    {
        /// <summary>Runs a query page by page (5,000 records each) and returns the records of every page.</summary>
        public static IEnumerable<Entity> RetrieveAll(this IOrganizationService service, QueryExpression query)
        {
            query.PageInfo = query.PageInfo ?? new PagingInfo { Count = 5000, PageNumber = 1 };
            EntityCollection page;
            do
            {
                page = service.RetrieveMultiple(query);
                foreach (var record in page.Entities) yield return record;
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
            while (page.MoreRecords);
        }

        /// <summary>A query with these conditions (column, value; a value array means In) and columns.</summary>
        public static QueryExpression Query(string entity, ColumnSet columns, params (string Column, object Value)[] conditions)
        {
            var query = new QueryExpression(entity) { ColumnSet = columns };
            foreach (var (column, value) in conditions)
            {
                if (value is object[] values) query.Criteria.AddCondition(column, ConditionOperator.In, values);
                else query.Criteria.AddCondition(column, ConditionOperator.Equal, value);
            }

            return query;
        }

        public static T Get<T>(this Entity entity, string column) => entity.GetAttributeValue<T>(column);

        /// <summary>An aliased (link-entity) column's value.</summary>
        public static T Aliased<T>(this Entity entity, string column) => entity.GetAttributeValue<AliasedValue>(column)?.Value is T value ? value : default(T);

        /// <summary>The owner, named from the formatted value when the reference carries no name.</summary>
        public static EntityReference Owner(this Entity entity)
        {
            var owner = entity.Get<EntityReference>("ownerid");
            if (owner != null && owner.Name == null && entity.FormattedValues.TryGetValue("ownerid", out var name)) owner.Name = name;
            return owner;
        }

        /// <summary>A JSON string literal ("null" for null).</summary>
        public static string Json(string value)
        {
            if (value == null) return "null";
            var builder = new StringBuilder("\"");
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default: if (c < 0x20) builder.Append("\\u").Append(((int)c).ToString("x4")); else builder.Append(c); break;
                }
            }

            return builder.Append('"').ToString();
        }

        /// <summary>The non-null texts joined by new lines, or null when there are none.</summary>
        public static string Lines(params string[] texts)
        {
            var text = string.Join("\n", texts.Where(t => t != null));
            return text.Length == 0 ? null : text;
        }
    }
}
