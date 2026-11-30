using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Reflection;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

namespace ApprovalAdministrationTool
{
    // Do not forget to update version number and author (company attribute) in AssemblyInfo.cs class
    // Categories are not ExportMetadata: they are set on the tool's Tool Library listing on xrmtoolbox.com when publishing.
    // Planned: Power Automate, Processes, Security
    // (Tool Library categories: Data, Customizations, Development, Configuration, Security, Migration, Solutions,
    //  Troubleshooting, Documentation, Plugins, User Interface, Comparison, Processes, Reporting, Portal,
    //  Power Automate, Power Pages, Power BI)
    [Export(typeof(IXrmToolBoxPlugin)),
        ExportMetadata("Name", "PA Approval Admin Tool"),
        ExportMetadata("Description", "Empower your Approval Administration Functions: Delegate, Approve on behalf of another user and more!"),
        // 32x32 and 80x80 base64 PNGs of Media\Images\ThumbsUp.png, kept in Resources\PluginIcons.cs
        ExportMetadata("SmallImageBase64", PluginIcons.SmallImageBase64),
        ExportMetadata("BigImageBase64", PluginIcons.BigImageBase64),
        ExportMetadata("BackgroundColor", "Lavender"),
        ExportMetadata("PrimaryFontColor", "Black"),
        ExportMetadata("SecondaryFontColor", "Gray")]
    public class ApprovalPlugin : PluginBase
    {
        // Third-party DLLs that XrmToolBox does not provide (MSAL, for the Teams Approvals sign-in) ship in
        // Plugins\ApprovalAdministrationTool\, as the Tool Library asks, so they cannot clash with another tool's copies.
        // The handler is shared by the whole XrmToolBox process: it must return null, never throw, when it has no match.
        static ApprovalPlugin() => AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
        {
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(typeof(ApprovalPlugin).Assembly.Location), nameof(ApprovalAdministrationTool), new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(path) ? Assembly.LoadFrom(path) : null;
            }
            catch { return null; }
        };

        public override IXrmToolBoxPluginControl GetControl() => new ApprovalAdminControl();
    }
}
