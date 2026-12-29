// Lab tools: what the upstream tools leave out for building a test rig from scratch - project and device creation,
// network wiring for a PROFIBUS DP master system, and download. Download stops the CPU, so it always asks the human
// through an MCP elicitation and refuses without an explicit "Yes, download" answer; there is no option that skips it.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Download;
using Siemens.Engineering.Download.Configurations;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.Online;
using Siemens.Engineering.Online.Configurations;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.Connection;
using Siemens.Engineering.Umac;
using TiaMcpServer.Siemens;
using SdkMcpServer = global::ModelContextProtocol.Server.McpServer;

namespace TiaMcpServer.Siemens
{
    public partial class Portal
    {
        public string LabCreateProject(string directory, string name)
        {
            var portal = _portal ?? throw new PortalException(PortalErrorCode.InvalidState, "Not connected. Call 'Connect' first.");
            if (_session != null) { _session.Close(); _session = null; }
            if (_project != null) { (_project as Project)?.Close(); _project = null; }
            Directory.CreateDirectory(directory);
            var project = portal.Projects.Create(new DirectoryInfo(directory), name);
            _project = project;
            return project.Path.FullName;
        }

        public List<JsonObject> LabFindCatalog(string filter)
        {
            var portal = _portal ?? throw new PortalException(PortalErrorCode.InvalidState, "Not connected. Call 'Connect' first.");
            return portal.HardwareCatalog.Find(filter).Select(e => new JsonObject
            {
                ["typeIdentifier"] = e.TypeIdentifier,
                ["articleNumber"] = e.ArticleNumber,
                ["version"] = e.Version,
                ["catalogPath"] = e.CatalogPath,
                ["description"] = e.Description
            }).ToList();
        }

        public string LabAddDevice(string typeIdentifier, string name)
        {
            var device = LabProject().Devices.CreateWithItem(typeIdentifier, name, name);
            return device.Name;
        }

        public string LabSetNodeAddress(string deviceName, string netType, int index, string address, string subnetMask)
        {
            var node = LabNode(LabDevice(deviceName), LabNetType(netType), index);
            LabSetAddress(node, address);
            if (!string.IsNullOrEmpty(subnetMask)) node.SetAttribute("SubnetMask", subnetMask);
            return $"{deviceName} {netType}[{index}] address {address}";
        }

        public string LabConnectDpSlave(string masterName, string slaveName, int slaveAddress, string subnetName)
        {
            var masterIf = LabInterface(LabDevice(masterName), NetType.Profibus, 0);
            var masterNode = masterIf.Nodes.First();
            var subnet = masterNode.ConnectedSubnet ?? masterNode.CreateAndConnectToSubnet(subnetName);
            var controller = masterIf.IoControllers.FirstOrDefault()
                ?? throw new PortalException(PortalErrorCode.InvalidState, $"'{masterName}' has no DP master on its PROFIBUS interface.");
            var ioSystem = controller.IoSystem ?? controller.CreateIoSystem("DP-Mastersystem");

            var slaveIf = LabInterface(LabDevice(slaveName), NetType.Profibus, 0);
            var slaveNode = slaveIf.Nodes.First();
            if (slaveNode.ConnectedSubnet == null) slaveNode.ConnectToSubnet(subnet);
            LabSetAddress(slaveNode, slaveAddress.ToString());
            var connector = slaveIf.IoConnectors.FirstOrDefault()
                ?? throw new PortalException(PortalErrorCode.InvalidState, $"'{slaveName}' has no DP slave connector.");
            if (connector.ConnectedToIoSystem == null) connector.ConnectToIoSystem(ioSystem);
            return $"{slaveName} on {subnet.Name} at address {slaveAddress}, master system {ioSystem.Name}";
        }

        public string LabPlugModule(string deviceName, string typeIdentifier, string name, int slot)
        {
            var device = LabDevice(deviceName);
            // A GSD slave takes its modules on the head item, not on the device; plug into the first item that accepts.
            var host = LabItems(device.DeviceItems).FirstOrDefault(i => i.CanPlugNew(typeIdentifier, name, slot))
                ?? throw new PortalException(PortalErrorCode.InvalidState,
                    $"No item of '{deviceName}' accepts '{typeIdentifier}' in slot {slot} (slot taken, or wrong module for this device).");
            var item = host.PlugNew(typeIdentifier, name, slot);
            return $"{deviceName} slot {slot}: {item.Name} ({typeIdentifier})";
        }

        public JsonObject LabCompileDevice(string deviceName)
        {
            // Compiling the CPU item compiles the station: hardware configuration, its DP slaves, and the software.
            var cpu = LabItems(LabDevice(deviceName).DeviceItems).FirstOrDefault(i => i.GetService<SoftwareContainer>() != null)
                ?? throw new PortalException(PortalErrorCode.NotFound, $"'{deviceName}' has no CPU.");
            var compilable = cpu.GetService<ICompilable>()
                ?? throw new PortalException(PortalErrorCode.InvalidState, $"'{deviceName}' cannot be compiled.");
            var result = compilable.Compile();
            var messages = new JsonArray();
            LabCollectCompile(result.Messages, messages, 0);
            return new JsonObject
            {
                ["state"] = result.State.ToString(),
                ["errorCount"] = result.ErrorCount,
                ["warningCount"] = result.WarningCount,
                ["messages"] = messages
            };
        }

        private static void LabCollectCompile(CompilerResultMessageComposition list, JsonArray into, int depth)
        {
            foreach (CompilerResultMessage m in list)
            {
                if (m.State != CompilerResultState.Success || depth < 2)
                    into.Add(new JsonObject { ["depth"] = depth, ["state"] = m.State.ToString(), ["path"] = m.Path, ["message"] = m.Description });
                LabCollectCompile(m.Messages, into, depth + 1);
            }
        }

        public string LabConfidentialData(string deviceName, string action, string passwordFile)
        {
            var configurator = LabCpu(deviceName).GetService<PlcMasterSecretConfigurator>()
                ?? throw new PortalException(PortalErrorCode.InvalidState, $"'{deviceName}' has no confidential-data protection setting.");
            switch (action.ToLowerInvariant())
            {
                case "status": break;
                case "protect": configurator.Protect(LabReadSecret(passwordFile)); break;
                case "unprotect": configurator.Unprotect(); break;
                default: throw new PortalException(PortalErrorCode.InvalidParams, $"Unknown action '{action}': use status, protect or unprotect.");
            }
            return configurator.MasterSecretConfiguration.ToString();
        }

        // Reads a password from a file on this host, so it never travels in a tool argument. First line, trimmed.
        private static SecureString LabReadSecret(string passwordFile)
        {
            if (string.IsNullOrEmpty(passwordFile) || !File.Exists(passwordFile))
                throw new PortalException(PortalErrorCode.NotFound, $"Password file '{passwordFile}' not found on the TIA Portal host.");
            var secret = new SecureString();
            foreach (var c in File.ReadAllLines(passwordFile).FirstOrDefault()?.Trim() ?? "") secret.AppendChar(c);
            if (secret.Length == 0) throw new PortalException(PortalErrorCode.InvalidParams, $"Password file '{passwordFile}' is empty.");
            secret.MakeReadOnly();
            return secret;
        }

        public JsonObject LabAnonymousFullAccess(string deviceName, string roleName)
        {
            var umac = LabProject().GetService<UmacConfigurator>()
                ?? throw new PortalException(PortalErrorCode.NotSupported, "This project offers no user management.");
            // Where the UMAC view of a device hangs is not documented; look on the device, its items and the PLC software.
            var station = LabDevice(deviceName);
            var providers = new List<IEngineeringServiceProvider> { station };
            providers.AddRange(LabItems(station.DeviceItems));
            if (LabCpu(deviceName).GetService<SoftwareContainer>()?.Software is IEngineeringServiceProvider sw) providers.Add(sw);
            var device = providers.Select(p => p.GetService<UmacDevice>()).FirstOrDefault(d => d != null)
                ?? throw new PortalException(PortalErrorCode.NotSupported,
                    $"'{deviceName}' takes no runtime rights. System roles: {string.Join(", ", umac.SystemRoles.Select(r => r.Name))}");
            var rights = device.AvailableDeviceFunctionRights.ToList();
            var full = rights.FirstOrDefault(r => LabIsFullAccess(r.Name) || LabIsFullAccess(r.Identifier))
                ?? throw new PortalException(PortalErrorCode.NotFound,
                    $"No 'Full access' right on '{deviceName}'. Rights offered: {string.Join(", ", rights.Select(r => r.Name))}");

            var role = umac.CustomRoles.Find(roleName) ?? umac.CustomRoles.Create(roleName, "Lab: full runtime access for anonymous users");
            if (!role.GetAssignedDeviceFunctionRights(device).Any(r => r.Identifier == full.Identifier))
                role.AssignDeviceFunctionRight(device, full);
            umac.ActivateAnonymousUser();
            var anonymous = umac.AnonymousUser;
            if (anonymous.Roles.Find(roleName) == null) anonymous.Roles.Add(role);
            return new JsonObject
            {
                ["anonymousUser"] = anonymous.Name,
                ["active"] = anonymous.IsActive,
                ["role"] = role.Name,
                ["right"] = full.Name
            };
        }

        private static bool LabIsFullAccess(string? text) =>
            text != null && text.Replace(" ", "").IndexOf("FullAccess", StringComparison.OrdinalIgnoreCase) >= 0;

        private DeviceItem LabCpu(string deviceName) =>
            LabItems(LabDevice(deviceName).DeviceItems).FirstOrDefault(i => i.GetService<SoftwareContainer>() != null)
                ?? throw new PortalException(PortalErrorCode.NotFound, $"'{deviceName}' has no CPU.");

        public List<JsonObject> LabDownloadTargets(string deviceName)
        {
            var configuration = LabDownloadProvider(deviceName).Configuration;
            var rows = new List<JsonObject>();
            foreach (ConfigurationMode mode in configuration.Modes)
                foreach (ConfigurationPcInterface pc in mode.PcInterfaces)
                    foreach (ConfigurationTargetInterface target in pc.TargetInterfaces)
                        rows.Add(new JsonObject
                        {
                            ["mode"] = mode.Name,
                            ["pcInterface"] = pc.Name,
                            ["pcInterfaceNumber"] = pc.Number,
                            ["target"] = target.Name
                        });
            return rows;
        }

        public JsonObject LabDownload(string deviceName, string mode, string pcInterface, int pcInterfaceNumber, string target, string passwordFile)
        {
            var provider = LabDownloadProvider(deviceName);
            var pc = provider.Configuration.Modes.Find(mode)?.PcInterfaces.Find(pcInterface, pcInterfaceNumber)
                ?? throw new PortalException(PortalErrorCode.NotFound, $"No PG/PC interface '{pcInterface}' ({pcInterfaceNumber}) in mode '{mode}'. Call 'LabDownloadTargets'.");
            var targetIf = pc.TargetInterfaces.Find(target)
                ?? throw new PortalException(PortalErrorCode.NotFound, $"No target interface '{target}'. Call 'LabDownloadTargets'.");

            var seen = new List<string>();
            var unhandled = new List<string>();
            var secret = string.IsNullOrEmpty(passwordFile) ? null : LabReadSecret(passwordFile);
            var legitimation = new List<string>();
            OnlineConfigurationDelegate onLegitimation = c => LabOnlineLegitimation(c, secret, legitimation);
            provider.Configuration.OnlineLegitimation += onLegitimation;
            DownloadResult result;
            try
            {
                result = provider.Download(targetIf,
                    pre => LabPreDownload(pre, secret, seen, unhandled),
                    post => LabPostDownload(post, seen, unhandled),
                    DownloadOptions.Hardware | DownloadOptions.Software);
            }
            catch (Exception ex)
            {
                throw new PortalException(PortalErrorCode.InvalidState,
                    $"Download failed: {ex.Message.Trim()} | online questions answered: [{string.Join("; ", legitimation)}]" +
                    $" | pre-download: [{string.Join("; ", seen)}] | unhandled: [{string.Join("; ", unhandled)}]");
            }
            finally
            {
                provider.Configuration.OnlineLegitimation -= onLegitimation;
            }

            var messages = new JsonArray();
            LabCollect(result.Messages, messages, 0);
            return new JsonObject
            {
                ["state"] = result.State.ToString(),
                ["errorCount"] = result.ErrorCount,
                ["warningCount"] = result.WarningCount,
                ["onlineQuestions"] = new JsonArray(legitimation.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                ["configurations"] = new JsonArray(seen.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                ["unhandled"] = new JsonArray(unhandled.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
                ["messages"] = messages
            };
        }

        // Answers the pre-download questions TIA would show in its dialog: stop the CPU, download consistently,
        // overwrite system data, give the confidential-data password when a file was named, and make the project's users and roles the CPU's. Anything not listed is recorded and left at TIA's default, which blocks the download.
        private static void LabPreDownload(DownloadConfiguration c, SecureString? secret, List<string> seen, List<string> unhandled)
        {
            seen.Add(c.GetType().Name);
            switch (c)
            {
                case StopModules s: s.CurrentSelection = StopModulesSelections.StopAll; break;
                case ConsistentBlocksDownload s: s.CurrentSelection = ConsistentBlocksDownloadSelections.ConsistentDownload; break;
                case OverwriteSystemData s: s.CurrentSelection = OverwriteSystemDataSelections.Overwrite; break;
                case AlarmTextLibrariesDownload s: s.CurrentSelection = AlarmTextLibrariesDownloadSelections.ConsistentDownload; break;
                case CheckBeforeDownload s: s.Checked = true; break;
                case PlcMasterSecretPassword s when secret != null: s.SetPassword(secret); break;
                case UserManagementDownload s: s.CurrentSelection = UserManagementPreDownloadSelections.DownloadAllUserManagementDataResetToProject; break;
                default: unhandled.Add(c.GetType().Name + ": " + c.Message); break;
            }
        }

        // Answers what the CPU asks while the connection is set up, which the GUI would show as dialogs: trust its TLS
        // certificate (trust on first use; the fingerprint is reported so it can be checked), log in as the anonymous
        // user, and give a password from the password file when one is asked for.
        private static void LabOnlineLegitimation(OnlineConfiguration c, SecureString? secret, List<string> log)
        {
            switch (c)
            {
                case TlsVerificationConfiguration t:
                    var cert = t.Certificates.Count > 0 ? t.Certificates[0].Certificate : null;
                    log.Add($"TLS certificate of '{t.PlcName}' ({t.CurrentSelection}): subject '{cert?.Subject}', " +
                            $"SHA1 {cert?.Thumbprint}, valid to {cert?.NotAfter:yyyy-MM-dd} -> Trusted");
                    t.CurrentSelection = TlsVerificationConfigurationSelection.Trusted;
                    break;
                case OnlineAuthenticationConfiguration a:
                    var types = string.Join(",", a.GetSupportedAuthenticationTypes().Select(x => x.CurrentUserType));
                    a.OnlineCredentials.Type = UserType.AnonymousUser;
                    log.Add($"Login (supported: {types}) -> AnonymousUser");
                    break;
                case OnlinePasswordConfiguration p when secret != null:
                    p.SetPassword(secret);
                    log.Add($"{c.GetType().Name} -> password from file");
                    break;
                default:
                    log.Add($"{c.GetType().Name}: not answered");
                    break;
            }
        }

        private static void LabPostDownload(DownloadConfiguration c, List<string> seen, List<string> unhandled)
        {
            seen.Add(c.GetType().Name);
            switch (c)
            {
                case StartModules s: s.CurrentSelection = StartModulesSelections.StartModule; break;
                default: unhandled.Add(c.GetType().Name + ": " + c.Message); break;
            }
        }

        private static void LabCollect(DownloadResultMessageComposition list, JsonArray into, int depth)
        {
            foreach (DownloadResultMessage m in list)
            {
                into.Add(new JsonObject { ["depth"] = depth, ["state"] = m.State.ToString(), ["message"] = m.Message });
                LabCollect(m.Messages, into, depth + 1);
            }
        }

        // The 'Address' attribute is a string for Ethernet nodes; for PROFIBUS the type is not documented, so try the
        // plausible ones in turn and report what TIA says about the last.
        private static void LabSetAddress(Node node, string address)
        {
            var candidates = new List<object> { address };
            if (long.TryParse(address, out var n)) { candidates.Add((int)n); candidates.Add(n); candidates.Add((uint)n); }
            Exception? last = null;
            foreach (var value in candidates)
            {
                try { node.SetAttribute("Address", value); return; }
                catch (EngineeringException ex) { last = ex; }
            }
            throw last!;
        }

        private Project LabProject() =>
            _project as Project ?? throw new PortalException(PortalErrorCode.InvalidState, "No local project is open.");

        private Device LabDevice(string name) =>
            LabProject().Devices.Find(name) ?? throw new PortalException(PortalErrorCode.NotFound, $"No device '{name}'. Call 'GetProjectTree'.");

        private static NetType LabNetType(string netType) =>
            (NetType)Enum.Parse(typeof(NetType), netType, ignoreCase: true);

        private static IEnumerable<DeviceItem> LabItems(DeviceItemComposition items)
        {
            foreach (DeviceItem item in items)
            {
                yield return item;
                foreach (var child in LabItems(item.DeviceItems)) yield return child;
            }
        }

        private static NetworkInterface LabInterface(Device device, NetType netType, int index)
        {
            var found = LabItems(device.DeviceItems)
                .Select(i => i.GetService<NetworkInterface>())
                .Where(n => n != null && n.InterfaceType == netType)
                .ToList();
            if (index >= found.Count)
                throw new PortalException(PortalErrorCode.NotFound, $"'{device.Name}' has {found.Count} {netType} interface(s); index {index} is out of range.");
            return found[index];
        }

        private static Node LabNode(Device device, NetType netType, int index) => LabInterface(device, netType, index).Nodes.First();

        private DownloadProvider LabDownloadProvider(string deviceName)
        {
            var cpu = LabItems(LabDevice(deviceName).DeviceItems).FirstOrDefault(i => i.GetService<SoftwareContainer>() != null)
                ?? throw new PortalException(PortalErrorCode.NotFound, $"'{deviceName}' has no CPU.");
            return cpu.GetService<DownloadProvider>()
                ?? throw new PortalException(PortalErrorCode.InvalidState, $"'{deviceName}' offers no download.");
        }
    }
}

namespace TiaMcpServer.ModelContextProtocol
{
    public static partial class McpServer
    {
        private const string LabDownloadConfirmation = "Yes, download and stop the CPU";

        [WriteTool]
        [McpServerTool(Name = "LabCreateProject", Title = "Create project (lab)", Destructive = true, OpenWorld = false),
         Description("Create a new empty TIA Portal project and make it the current one. Closes the open project without saving it")]
        public static JsonObject LabCreateProject(
            [Description("directory: parent directory on the TIA Portal host, e.g. C:\\TiaProjects")] string directory,
            [Description("name: project name; the project is created in <directory>\\<name>")] string name)
        {
            return LabRun("LabCreateProject", () => new JsonObject { ["path"] = Portal.LabCreateProject(directory, name), ["meta"] = OkMeta() });
        }

        [McpServerTool(Name = "LabFindCatalog", Title = "Find in hardware catalog (lab)", ReadOnly = true, OpenWorld = false),
         Description("Search the TIA Portal hardware catalog, including installed GSD devices, for type identifiers to pass to 'LabAddDevice'")]
        public static JsonObject LabFindCatalog(
            [Description("filter: text matched against catalog entries, e.g. '6ES7 516-3AP03' or 'HIL'")] string filter)
        {
            var rows = LabRun("LabFindCatalog", () => Portal.LabFindCatalog(filter), write: false);
            return new JsonObject { ["count"] = rows.Count, ["items"] = new JsonArray(rows.Cast<JsonNode>().ToArray()) };
        }

        [WriteTool]
        [McpServerTool(Name = "LabAddDevice", Title = "Add device (lab)", Destructive = true, OpenWorld = false),
         Description("Add a device to the open project by type identifier, e.g. 'OrderNumber:6ES7 516-3AP03-0AB0/V4.1' or a 'GSD:...' identifier from 'LabFindCatalog'")]
        public static JsonObject LabAddDevice(
            [Description("typeIdentifier: catalog type identifier")] string typeIdentifier,
            [Description("name: device name, e.g. PLC_1")] string name)
        {
            return LabRun("LabAddDevice", () => new JsonObject { ["device"] = Portal.LabAddDevice(typeIdentifier, name), ["meta"] = OkMeta() });
        }

        [WriteTool]
        [McpServerTool(Name = "LabSetNodeAddress", Title = "Set interface address (lab)", Destructive = true, OpenWorld = false),
         Description("Set the address of a device's network interface: an IP address for Ethernet (PROFINET), a station number for PROFIBUS")]
        public static JsonObject LabSetNodeAddress(
            [Description("deviceName: device name")] string deviceName,
            [Description("netType: Ethernet or Profibus")] string netType,
            [Description("index: 0-based index among the device's interfaces of that type (X1 = 0, X2 = 1)")] int index,
            [Description("address: IP address, or PROFIBUS station number")] string address,
            [Description("subnetMask: Ethernet only, e.g. 255.255.255.0; empty leaves it")] string subnetMask = "")
        {
            return LabRun("LabSetNodeAddress", () => new JsonObject { ["result"] = Portal.LabSetNodeAddress(deviceName, netType, index, address, subnetMask), ["meta"] = OkMeta() });
        }

        [WriteTool]
        [McpServerTool(Name = "LabConnectDpSlave", Title = "Connect DP slave (lab)", Destructive = true, OpenWorld = false),
         Description("Put a DP slave on the PROFIBUS subnet of a CPU's DP interface and assign it to the CPU's DP master system, creating the subnet and master system if needed")]
        public static JsonObject LabConnectDpSlave(
            [Description("masterName: CPU device name")] string masterName,
            [Description("slaveName: slave device name")] string slaveName,
            [Description("slaveAddress: PROFIBUS station number of the slave")] int slaveAddress,
            [Description("subnetName: subnet name when one has to be created")] string subnetName = "PROFIBUS_1")
        {
            return LabRun("LabConnectDpSlave", () => new JsonObject { ["result"] = Portal.LabConnectDpSlave(masterName, slaveName, slaveAddress, subnetName), ["meta"] = OkMeta() });
        }

        [WriteTool]
        [McpServerTool(Name = "LabPlugModule", Title = "Plug module (lab)", Destructive = true, OpenWorld = false),
         Description("Plug a module into a slot of a device, e.g. an I/O module from a GSD (type identifier 'GSD:<file>/M/<n>' from 'LabFindCatalog') into a DP slave. For a DP slave the order of modules is part of the configuration the slave checks, so plug them in slot order")]
        public static JsonObject LabPlugModule(
            [Description("deviceName: device to plug into, e.g. a DP slave")] string deviceName,
            [Description("typeIdentifier: module type identifier from 'LabFindCatalog'")] string typeIdentifier,
            [Description("name: name for the new module")] string name,
            [Description("slot: slot number; DP slave modules start at 1")] int slot)
        {
            return LabRun("LabPlugModule", () => new JsonObject { ["result"] = Portal.LabPlugModule(deviceName, typeIdentifier, name, slot), ["meta"] = OkMeta() });
        }

        [McpServerTool(Name = "LabCompileDevice", Title = "Compile station (lab)", ReadOnly = false, Destructive = false, OpenWorld = false),
         Description("Compile a CPU's station: hardware configuration including its DP slaves, and its software. 'TiaCompile' compiles software only")]
        public static JsonObject LabCompileDevice([Description("deviceName: CPU device name")] string deviceName)
        {
            return LabRun("LabCompileDevice", () => Portal.LabCompileDevice(deviceName), write: false);
        }

        [McpServerTool(Name = "LabConfidentialData", Title = "Confidential PLC data protection (lab)", Destructive = true, OpenWorld = false),
         Description("Show or set how a CPU protects its confidential configuration data (keys, certificates). S7-1500 firmware 3.1 and later will not compile without a setting. 'protect' reads the password from a file on the TIA Portal host so it never appears in a tool call; 'unprotect' selects protection without a password")]
        public static JsonObject LabConfidentialData(
            [Description("deviceName: CPU device name")] string deviceName,
            [Description("action: status, protect or unprotect")] string action,
            [Description("passwordFile: for protect, path of a file on the TIA Portal host whose first line is the password")] string passwordFile = "")
        {
            var write = !string.Equals(action, "status", StringComparison.OrdinalIgnoreCase);
            return LabRun("LabConfidentialData", () => new JsonObject { ["state"] = Portal.LabConfidentialData(deviceName, action, passwordFile), ["meta"] = OkMeta() }, write);
        }

        [WriteTool]
        [McpServerTool(Name = "LabAnonymousFullAccess", Title = "Anonymous full access (lab)", Destructive = true, OpenWorld = false),
         Description("Give a CPU the firmware 4.x equivalent of 'no protection': activate the anonymous user and give it a role holding the CPU's 'Full access' runtime right. Anyone who can reach the CPU can then go online, download and stop it without logging in. For lab rigs only")]
        public static JsonObject LabAnonymousFullAccess(
            [Description("deviceName: CPU device name")] string deviceName,
            [Description("roleName: custom role to create or reuse")] string roleName = "LabFullAccess")
        {
            return LabRun("LabAnonymousFullAccess", () => { var r = Portal.LabAnonymousFullAccess(deviceName, roleName); r["meta"] = OkMeta(); return r; });
        }

        [McpServerTool(Name = "LabDownloadTargets", Title = "List download targets (lab)", ReadOnly = true, OpenWorld = false),
         Description("List the connection modes, PG/PC interfaces and target interfaces available for downloading to a CPU. Offline; changes nothing")]
        public static JsonObject LabDownloadTargets([Description("deviceName: CPU device name")] string deviceName)
        {
            var rows = LabRun("LabDownloadTargets", () => Portal.LabDownloadTargets(deviceName), write: false);
            return new JsonObject { ["count"] = rows.Count, ["items"] = new JsonArray(rows.Cast<JsonNode>().ToArray()) };
        }

        [WriteTool]
        [McpServerTool(Name = "LabDownload", Title = "Download to CPU (lab)", Destructive = true, OpenWorld = true),
         Description("Download hardware and software to the real CPU. This STOPS the CPU. The human is always asked to confirm in a dialog; do not ask in the chat first, and never retry a declined download")]
        public static async Task<JsonObject> LabDownload(
            SdkMcpServer server,
            [Description("deviceName: CPU device name")] string deviceName,
            [Description("mode: connection mode from 'LabDownloadTargets', e.g. PN/IE")] string mode,
            [Description("pcInterface: PG/PC interface name from 'LabDownloadTargets'")] string pcInterface,
            [Description("pcInterfaceNumber: PG/PC interface number from 'LabDownloadTargets'")] int pcInterfaceNumber,
            [Description("target: target interface name from 'LabDownloadTargets'")] string target,
            CancellationToken cancellationToken,
            [Description("passwordFile: optional file on the TIA Portal host holding the confidential-data password, answered if the download asks for it")] string passwordFile = "")
        {
            WritePolicy.EnsureEnabled("LabDownload");
            var answer = await server.ElicitAsync(new ElicitRequestParams
            {
                Message = $"Download hardware and software to '{deviceName}' via '{pcInterface}' -> '{target}'? The CPU will be STOPPED and restarted.",
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        ["confirmation"] = new ElicitRequestParams.UntitledMultiSelectEnumSchema
                        {
                            Title = "Confirmation",
                            MinItems = 1,
                            Items = new ElicitRequestParams.UntitledEnumItemsSchema { Enum = new List<string> { LabDownloadConfirmation } }
                        }
                    },
                    Required = new List<string> { "confirmation" }
                }
            }, cancellationToken).ConfigureAwait(false);

            var accepted = answer.Action == "accept" && answer.Content != null &&
                answer.Content.TryGetValue("confirmation", out var value) && value.ToString().Contains(LabDownloadConfirmation);
            if (!accepted)
                return new JsonObject { ["state"] = "Declined", ["message"] = "Download not confirmed; nothing was sent to the CPU." };

            return LabRun("LabDownload", () => Portal.LabDownload(deviceName, mode, pcInterface, pcInterfaceNumber, target, passwordFile), write: false);
        }

        private static T LabRun<T>(string toolName, Func<T> body, bool write = true)
        {
            if (write) WritePolicy.EnsureEnabled(toolName);
            try
            {
                return body();
            }
            catch (PortalException pex)
            {
                throw new McpException(pex.Message, pex);
            }
            catch (Exception ex) when (ex is not McpException)
            {
                throw new McpException($"'{toolName}' failed: {ex.GetType().Name}: {ex.Message}", ex);
            }
        }
    }
}
