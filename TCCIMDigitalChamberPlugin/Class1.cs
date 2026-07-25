namespace TCCIMDigitalChamberPlugin
{
    // ============================================================================
    // CaseResolvedCrmServiceSync.cs
    //
    // Plugin: On CloseIncident (Post-Operation, Async) -> Fetch Case data,
    // resolve Workspace via national id, then PUT a new CRM service item to
    // that Workspace's services facet.
    //
    // IMPORTANT REGISTRATION SETTINGS:
    //   Message:          CloseIncident
    //   Primary Entity:   incident
    //   Stage:            Post-Operation (40)
    //   Execution Mode:   Asynchronous
    //   Isolation Mode:   None (Full Trust)  <-- REQUIRED for File I/O logging
    //
    // Unsecure Configuration (JSON), example:
    //   {
    //     "BaseUrl": "https://dev.profileb.arnacore.ir",
    //     "LogFolder": "D:\\CRMLogs\\CustomerServiceSync"
    //   }
    //
    // Secure Configuration (JSON), example:
    //   {
    //     "ApiKey": "6e983ab4-4f31-4d42-8fb4-4477d9af1b57"
    //   }
    //
    // Dependencies:
    //   Newtonsoft.Json.dll must be registered as a dependent/step assembly
    //   (or ILMerge'd into this plugin assembly) since Isolation Mode = None
    //   allows referencing external assemblies directly via the Plugin
    //   Registration Tool's "Register New Assembly" with dependencies.
    //
    // KNOWN OPEN ITEM:
    //   The exact JSON shape returned by
    //   GET /v1/people/bynationalid/{nationalId}/workspaces
    //   was not confirmed with a real sample response. ExtractFirstWorkspaceId()
    //   below tries several common shapes. Once you have a real sample response,
    //   send it over so this method can be pinned down precisely.
    // ============================================================================

    using System;
    using System.IO;
    using System.Net;
    using System.Net.Http;
    using System.Net.Http.Headers;
    using System.Security.Principal;
    using System.Text;
    using System.Threading.Tasks;
    using System.Xml;
    using Microsoft.Xrm.Sdk;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    // Removed an invalid "using static" reference that doesn't exist in .NET Framework 4.5.2

    namespace CustomerServiceSync
    {
        public class CaseResolvedCrmServiceSync : IPlugin
        {
            // Field logical names (per confirmed mapping)
            private const string CaseCustomerField = "customerid";
            private const string CaseTitleField = "title";
            private const string CaseDescriptionField = "description";
            private const string CaseOwnerField = "ownerid";
            private const string CaseCreatedOnField = "createdon";

            private const string ContactNationalCodeField = "datam_nationalcode";
            private const string AccountNationalIdField = "datam_nationalid";

            private const string ContactLogicalName = "contact";
            private const string AccountLogicalName = "account";
            private const string SystemUserLogicalName = "systemuser";

            public void Execute(IServiceProvider serviceProvider)
            {
                // Initialize embedded dependency loader so Newtonsoft.Json can be resolved when embedded.
                EmbeddedDependencyLoader.Init();

                ITracingService tracingService =
                    (ITracingService)serviceProvider.GetService(typeof(ITracingService));

                IPluginExecutionContext context =
                    (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));

                IOrganizationServiceFactory serviceFactory =
                    (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));

                IOrganizationService service = serviceFactory.CreateOrganizationService(context.UserId);

                // Unsecure / Secure configuration passed by the registration step
                string unsecureConfig = context.PrimaryEntityId != Guid.Empty
                    ? GetUnsecureConfig(serviceProvider)
                    : GetUnsecureConfig(serviceProvider);
                string secureConfig = GetSecureConfig(serviceProvider);

                PluginConfig config = PluginConfig.Parse(unsecureConfig, secureConfig);
                FileLogger logger = new FileLogger(config.LogFolder);

                try
                {
                    if (context.MessageName != "CloseIncident")
                    {
                        return; // Safety guard: only react to CloseIncident
                    }

                    // The Target for CloseIncident is an incidentresolution activity
                    // that has an IncidentId reference. We only need the incident id.
                    Entity incidentResolution = context.InputParameters.Contains("IncidentResolution")
                        ? (Entity)context.InputParameters["IncidentResolution"]
                        : null;

                    Guid incidentId = ResolveIncidentId(context, incidentResolution);

                    if (incidentId == Guid.Empty)
                    {
                        logger.LogError("Could not resolve IncidentId from CloseIncident context. Aborting.");
                        return;
                    }

                    // Run the whole flow synchronously inside this (already async) plugin.
                    ProcessCase(service, incidentId, config, logger);
                }
                catch (Exception ex)
                {
                    // Never throw: a failure here must not affect Case closing.
                    logger.LogError("Unhandled exception in CaseResolvedCrmServiceSync: " + ex);
                }
            }

            private Guid ResolveIncidentId(IPluginExecutionContext context, Entity incidentResolution)
            {
                if (incidentResolution != null && incidentResolution.Contains("incidentid"))
                {
                    EntityReference incidentRef = incidentResolution["incidentid"] as EntityReference;
                    if (incidentRef != null)
                    {
                        return incidentRef.Id;
                    }
                }

                // Fallback: some deployments expose the primary entity id directly.
                if (context.PrimaryEntityId != Guid.Empty)
                {
                    return context.PrimaryEntityId;
                }

                return Guid.Empty;
            }

            private void ProcessCase(IOrganizationService service, Guid incidentId, PluginConfig config, FileLogger logger)
            {
                Entity caseEntity = service.Retrieve("incident", incidentId, new Microsoft.Xrm.Sdk.Query.ColumnSet(
                    CaseCustomerField, CaseTitleField, CaseDescriptionField, CaseOwnerField, CaseCreatedOnField));

                EntityReference customerRef = caseEntity.GetAttributeValue<EntityReference>(CaseCustomerField);
                EntityReference ownerRef = caseEntity.GetAttributeValue<EntityReference>(CaseOwnerField);

                string title = caseEntity.GetAttributeValue<string>(CaseTitleField) ?? string.Empty;
                string description = caseEntity.GetAttributeValue<string>(CaseDescriptionField) ?? string.Empty;
                DateTime? createdOn = caseEntity.Contains(CaseCreatedOnField)
                    ? caseEntity.GetAttributeValue<DateTime>(CaseCreatedOnField)
                    : (DateTime?)null;

                if (customerRef == null)
                {
                    logger.LogError(string.Format("Case {0} has no Customer set. Aborting (silent).", incidentId));
                    return;
                }

                // --- Resolve national id + customer full name from Contact or Account ---
                string nationalId;
                string contactFullName;

                if (!TryResolveCustomer(service, customerRef, out nationalId, out contactFullName, logger))
                {
                    logger.LogError(string.Format(
                        "Case {0}: could not resolve national id for customer {1} ({2}). Aborting (silent).",
                        incidentId, customerRef.Id, customerRef.LogicalName));
                    return;
                }

                // --- Resolve consultant (Owner) full name; Owner is always a User per business rule ---
                string consultantCode = ownerRef != null ? ownerRef.Id.ToString() : string.Empty;
                string consultantFullName = string.Empty;

                if (ownerRef != null && string.Equals(ownerRef.LogicalName, SystemUserLogicalName, StringComparison.OrdinalIgnoreCase))
                {
                    Entity user = service.Retrieve(SystemUserLogicalName, ownerRef.Id,
                        new Microsoft.Xrm.Sdk.Query.ColumnSet("fullname"));
                    consultantFullName = user.GetAttributeValue<string>("fullname") ?? string.Empty;
                }

                string serviceDate = (createdOn ?? DateTime.UtcNow).ToString("yyyy-MM-dd");

                // --- Call the external API synchronously (this whole plugin already runs Async) ---
                try
                {
                    RunAsync(config, nationalId, title, description, consultantCode,
                        consultantFullName, contactFullName, serviceDate, logger, incidentId).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    logger.LogError(string.Format("Case {0}: external service call failed: {1}", incidentId, ex));
                }
            }

            private bool TryResolveCustomer(IOrganizationService service, EntityReference customerRef,
                out string nationalId, out string fullName, FileLogger logger)
            {
                nationalId = null;
                fullName = null;

                if (string.Equals(customerRef.LogicalName, ContactLogicalName, StringComparison.OrdinalIgnoreCase))
                {
                    Entity contact = service.Retrieve(ContactLogicalName, customerRef.Id,
                        new Microsoft.Xrm.Sdk.Query.ColumnSet(ContactNationalCodeField, "fullname"));

                    nationalId = contact.GetAttributeValue<string>(ContactNationalCodeField);
                    fullName = contact.GetAttributeValue<string>("fullname");
                }
                else if (string.Equals(customerRef.LogicalName, AccountLogicalName, StringComparison.OrdinalIgnoreCase))
                {
                    Entity account = service.Retrieve(AccountLogicalName, customerRef.Id,
                        new Microsoft.Xrm.Sdk.Query.ColumnSet(AccountNationalIdField, "name"));

                    nationalId = account.GetAttributeValue<string>(AccountNationalIdField);
                    fullName = account.GetAttributeValue<string>("name");
                }
                else
                {
                    logger.LogError("Unexpected customer logical name: " + customerRef.LogicalName);
                    return false;
                }

                return !string.IsNullOrWhiteSpace(nationalId);
            }

            private async Task RunAsync(PluginConfig config, string nationalId, string title, string description,
                string consultantCode, string consultantFullName, string contactFullName, string serviceDate,
                FileLogger logger, Guid incidentId)
            {
                using (HttpClient client = new HttpClient())
                {
                    client.DefaultRequestHeaders.Add("X-Api-Key", config.ApiKey);
                    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                    // Step 1: GET workspaces for this national id
                    string workspacesUrl = string.Format(
                        "{0}/v1/people/bynationalid/{1}/workspaces?lang=fa-IR&labelMode=inline",
                        config.BaseUrl.TrimEnd('/'), Uri.EscapeDataString(nationalId));

                    HttpResponseMessage getResponse = await client.GetAsync(workspacesUrl);
                    string getBody = await getResponse.Content.ReadAsStringAsync();

                    logger.LogInfo(string.Format("Case {0}: GET workspaces [{1}] -> Status {2}, Body: {3}",
                        incidentId, workspacesUrl, (int)getResponse.StatusCode, getBody));

                    if (!getResponse.IsSuccessStatusCode)
                    {
                        logger.LogError(string.Format("Case {0}: GET workspaces failed with status {1}",
                            incidentId, (int)getResponse.StatusCode));
                        return;
                    }

                    string workspaceId = ExtractFirstWorkspaceId(getBody, nationalId, logger);

                    if (string.IsNullOrEmpty(workspaceId))
                    {
                        logger.LogError(string.Format(
                            "Case {0}: no Workspace found for national id {1}. Aborting (silent).",
                            incidentId, nationalId));
                        return;
                    }

                    // Step 2: PUT the new service item to that workspace
                    string payload = BuildServicePayload(title, description, consultantCode,
                        consultantFullName, contactFullName, serviceDate);

                    // Log payload for troubleshooting with the external API
                    logger.LogInfo(string.Format("Case {0}: PUT payload: {1}", incidentId, payload));

                    string putUrl = string.Format(
                        "{0}/v1/facets/workspace/{1}/workspace.profile.services",
                        config.BaseUrl.TrimEnd('/'), Uri.EscapeDataString(workspaceId));

                    HttpContent content = new StringContent(payload, Encoding.UTF8, "application/json");
                    HttpResponseMessage putResponse = await client.PutAsync(putUrl, content);
                    string putBody = await putResponse.Content.ReadAsStringAsync();

                    logger.LogInfo(string.Format("Case {0}: PUT service [{1}] -> Status {2}, Body: {3}",
                        incidentId, putUrl, (int)putResponse.StatusCode, putBody));

                    if (!putResponse.IsSuccessStatusCode)
                    {
                        logger.LogError(string.Format("Case {0}: PUT service failed with status {1}. Body: {2}",
                            incidentId, (int)putResponse.StatusCode, putBody));
                    }

                    // Persist a compact result file for this incident so operators can inspect request/response pairs
                    try
                    {
                        string resultsFolder = Path.Combine(config.LogFolder ?? string.Empty, "responses");
                        if (!Directory.Exists(resultsFolder)) Directory.CreateDirectory(resultsFolder);

                        var resultObj = new JObject
                        {
                            ["IncidentId"] = incidentId.ToString(),
                            ["Timestamp"] = DateTime.UtcNow.ToString("o"),
                            ["Get"] = new JObject
                            {
                                ["Url"] = workspacesUrl,
                                ["StatusCode"] = (int)getResponse.StatusCode,
                                ["Body"] = getBody
                            },
                            ["Put"] = new JObject
                            {
                                ["Url"] = putUrl,
                                ["StatusCode"] = (int)putResponse.StatusCode,
                                ["Body"] = putBody,
                                ["Payload"] = payload
                            }
                        };

                        string resultPath = Path.Combine(resultsFolder, string.Format("{0}_{1}.json", DateTime.Now.ToString("yyyyMMddHHmmss"), incidentId.ToString("N")));
                        File.WriteAllText(resultPath, resultObj.ToString(Formatting.Indented), Encoding.UTF8);
                        logger.LogInfo(string.Format("Case {0}: response written to {1}", incidentId, resultPath));
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(string.Format("Case {0}: failed to write response file: {1}", incidentId, ex.Message));
                    }
                }
            }

            /// <summary>
            /// Extracts the first Workspace id from the GET workspaces response.
            /// Confirmed real response shape (via curl test):
            ///   {
            ///     "value": [
            ///       {
            ///         "workspace": { "value": { "Id": { "value": "t:tccim:ws:..." }, ... } },
            ///         "membership": { ... },
            ///         "Status": { "value": "active" },
            ///         ...
            ///       },
            ///       { ... more entries ... }
            ///     ]
            ///   }
            /// i.e. the path to the first workspace id is: value[0].workspace.value.Id.value
            /// </summary>
            private string ExtractFirstWorkspaceId(string json, string nationalId, FileLogger logger)
            {
                try
                {
                    JToken root = JToken.Parse(json);

                    // Prefer workspace entry whose workspace.Code matches the nationalId (if present)
                    JArray entries = root.SelectToken("value") as JArray;
                    if (entries == null || entries.Count == 0)
                    {
                        logger.LogError("ExtractFirstWorkspaceId: 'value' array is missing or empty. Raw: " + json);
                        return null;
                    }

                    foreach (var entry in entries)
                    {
                        try
                        {
                            // Prefer Code match
                            var codeToken = entry.SelectToken("workspace.value.Code.value");
                            if (codeToken != null && codeToken.Type == JTokenType.String && string.Equals(codeToken.Value<string>(), nationalId, StringComparison.OrdinalIgnoreCase))
                            {
                                var idTok = entry.SelectToken("workspace.value.Id.value") ?? entry.SelectToken("workspace.value.Id") ?? entry.SelectToken("workspace.Id") ?? entry.SelectToken("Id");
                                if (idTok != null)
                                {
                                    return idTok.Type == JTokenType.String ? idTok.Value<string>() : (idTok.SelectToken("value")?.Value<string>());
                                }
                            }

                            // Prefer active membership
                            var membershipStatus = entry.SelectToken("membership.value.Status.value") ?? entry.SelectToken("membership.Status.value") ?? entry.SelectToken("membership.Status");
                            if (membershipStatus != null && membershipStatus.Type == JTokenType.String && string.Equals(membershipStatus.Value<string>(), "active", StringComparison.OrdinalIgnoreCase))
                            {
                                var idTok2 = entry.SelectToken("workspace.value.Id.value") ?? entry.SelectToken("workspace.value.Id") ?? entry.SelectToken("workspace.Id") ?? entry.SelectToken("Id");
                                if (idTok2 != null)
                                {
                                    return idTok2.Type == JTokenType.String ? idTok2.Value<string>() : (idTok2.SelectToken("value")?.Value<string>());
                                }
                            }

                            // Prefer workspace.IsActive == true
                            var isActive = entry.SelectToken("workspace.value.IsActive.value") ?? entry.SelectToken("workspace.IsActive");
                            if (isActive != null && isActive.Type == JTokenType.Boolean && isActive.Value<bool>())
                            {
                                var idTok3 = entry.SelectToken("workspace.value.Id.value") ?? entry.SelectToken("workspace.value.Id") ?? entry.SelectToken("workspace.Id") ?? entry.SelectToken("Id");
                                if (idTok3 != null)
                                {
                                    return idTok3.Type == JTokenType.String ? idTok3.Value<string>() : (idTok3.SelectToken("value")?.Value<string>());
                                }
                            }
                        }
                        catch { /* ignore and continue */ }
                    }

                    // If no matching Code found, fall back to first entry's Id
                    var first = entries[0];
                    var fallbackId = first.SelectToken("workspace.value.Id.value") ?? first.SelectToken("workspace.value.Id") ?? first.SelectToken("workspace.Id") ?? first.SelectToken("Id");
                    if (fallbackId != null)
                    {
                        return fallbackId.Type == JTokenType.String ? fallbackId.Value<string>() : (fallbackId.SelectToken("value")?.Value<string>());
                    }

                    return null;
                }
                catch (Exception ex)
                {
                    logger.LogError("ExtractFirstWorkspaceId: exception parsing JSON: " + ex);
                    return null;
                }
            }

            private string BuildServicePayload(string title, string description, string consultantCode,
                string consultantFullName, string contactFullName, string serviceDate)
            {
                var item = new JObject
                {
                    ["serviceType"] = new JObject { ["value"] = "consultation_phone" },
                    ["serviceName"] = new JObject { ["value"] = title },
                    ["serviceFee"] = new JObject { ["value"] = 0 },
                    ["description"] = new JObject { ["value"] = description },
                    ["consultantCode"] = new JObject { ["value"] = consultantCode },
                    ["consultantFullName"] = new JObject { ["value"] = consultantFullName },
                    ["contactFullName"] = new JObject { ["value"] = contactFullName },
                    ["serviceDate"] = new JObject { ["value"] = serviceDate }
                };

                var payload = new JObject
                {
                    ["value"] = new JObject
                    {
                        ["items"] = new JObject
                        {
                            ["value"] = new JArray(item)
                        }
                    }
                };

                return payload.ToString(Newtonsoft.Json.Formatting.None);
            }

            private string GetUnsecureConfig(IServiceProvider serviceProvider)
            {
                try
                {
                    var ctx = serviceProvider.GetService(typeof(IPluginExecutionContext));
                    if (ctx != null)
                    {
                        var prop = ctx.GetType().GetProperty("UnsecureConfiguration");
                        if (prop != null)
                        {
                            return prop.GetValue(ctx) as string ?? string.Empty;
                        }
                    }
                }
                catch
                {
                    // ignore
                }

                return string.Empty;
            }

            private string GetSecureConfig(IServiceProvider serviceProvider)
            {
                try
                {
                    var ctx = serviceProvider.GetService(typeof(IPluginExecutionContext));
                    if (ctx != null)
                    {
                        var prop = ctx.GetType().GetProperty("SecureConfiguration");
                        if (prop != null)
                        {
                            return prop.GetValue(ctx) as string ?? string.Empty;
                        }
                    }
                }
                catch
                {
                    // ignore
                }

                return string.Empty;
            }
        }

        internal class PluginConfig
        {
            public string BaseUrl { get; set; }
            public string LogFolder { get; set; }
            public string ApiKey { get; set; }

            public static PluginConfig Parse(string unsecureJson, string secureJson)
            {
                var config = new PluginConfig
                {
                    BaseUrl = "https://dev.profileb.arnacore.ir",
                    LogFolder = @"D:\CRMLogs\CustomerServiceSync",
                    ApiKey = string.Empty
                };

                try
                {
                    if (!string.IsNullOrWhiteSpace(unsecureJson))
                    {
                        JObject obj = JObject.Parse(unsecureJson);
                        if (obj["BaseUrl"] != null) config.BaseUrl = obj["BaseUrl"].Value<string>();
                        if (obj["LogFolder"] != null) config.LogFolder = obj["LogFolder"].Value<string>();
                    }
                }
                catch
                {
                    // fall back to defaults silently; will still attempt to log
                }

                try
                {
                    if (!string.IsNullOrWhiteSpace(secureJson))
                    {
                        JObject obj = JObject.Parse(secureJson);
                        if (obj["ApiKey"] != null) config.ApiKey = obj["ApiKey"].Value<string>();
                    }
                }
                catch
                {
                    // ignore
                }

                return config;
            }
        }

        /// <summary>
        /// Writes daily log files to the configured folder. One file per day,
        /// named yyyy-MM-dd.log, inside the configured LogFolder.
        /// Requires the plugin to run in Isolation Mode = None (Full Trust)
        /// and the CRM Async service account to have Write access to LogFolder.
        /// </summary>
        internal class FileLogger
        {
            private readonly string _folder;
            private static readonly object _lock = new object();

            public FileLogger(string folder)
            {
                _folder = folder;

                try
                {
                    if (!Directory.Exists(_folder))
                    {
                        Directory.CreateDirectory(_folder);
                    }
                }
                catch
                {
                    // If folder can't be created, subsequent writes will just fail silently (caught below).
                }
            }

            public void LogInfo(string message)
            {
                Write("INFO", message);
            }

            public void LogError(string message)
            {
                Write("ERROR", message);
            }

            private void Write(string level, string message)
            {
                try
                {
                    string filePath = Path.Combine(_folder, DateTime.Now.ToString("yyyy-MM-dd") + ".log");
                    string line = string.Format("[{0}] [{1}] {2}{3}",
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), level, message, Environment.NewLine);

                    lock (_lock)
                    {
                        File.AppendAllText(filePath, line, Encoding.UTF8);
                    }
                }
                catch
                {
                    // Logging must never throw and break the plugin flow.
                }
            }
        }
    }

}
