using System;
using System.Net;
using System.Text;
using System.Threading;
using Microsoft.Xrm.Sdk;

namespace TestHarness
{
    class Program
    {
        static void Main()
        {
            // Determine BaseUrl and ApiKey (can be overridden via env vars)
            string baseUrl = Environment.GetEnvironmentVariable("EXT_BASE_URL");
            if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "https://dev.app.arnacore.ir";
            string apiKey = Environment.GetEnvironmentVariable("EXT_API_KEY");
            if (apiKey == null) apiKey = string.Empty;

            bool startMockServer = baseUrl.Contains("localhost") || baseUrl.Contains("127.0.0.1");
            HttpListener listener = null;
            Thread serverThread = null;
            if (startMockServer)
            {
                // Start a simple HTTP listener to simulate external service (only for localhost testing)
                string url = "http://localhost:5001/";
                listener = new HttpListener();
                listener.Prefixes.Add(url);
                try
                {
                    listener.Start();
                    Console.WriteLine("Mock server listening at {0}", url);

                    serverThread = new Thread(() =>
                    {
                        while (listener.IsListening)
                        {
                            try
                            {
                                var ctx = listener.GetContext();
                                var req = ctx.Request;
                                var resp = ctx.Response;

                                if (req.HttpMethod == "GET" && req.RawUrl.Contains("/v1/people/bynationalid/"))
                                {
                                    // Return a workspace id for the requested national id
                                    string body = "{\"value\":[{\"workspace\":{\"value\":{\"Id\":{\"value\":\"test-workspace-1381872174\"}}}}]}";
                                    byte[] data = Encoding.UTF8.GetBytes(body);
                                    resp.StatusCode = 200;
                                    resp.ContentType = "application/json";
                                    resp.OutputStream.Write(data, 0, data.Length);
                                    resp.OutputStream.Close();
                                }
                                else if (req.HttpMethod == "PUT" && req.RawUrl.Contains("/v1/facets/workspace/"))
                                {
                                    // Simulate service creation and mark as complete in sample response
                                    string body = "{\"result\":\"service_created\", \"status\": \"complete\", \"message\": \"sample service recorded\"}";
                                    byte[] data = Encoding.UTF8.GetBytes(body);
                                    resp.StatusCode = 200;
                                    resp.ContentType = "application/json";
                                    resp.OutputStream.Write(data, 0, data.Length);
                                    resp.OutputStream.Close();
                                }
                                else
                                {
                                    resp.StatusCode = 404;
                                    resp.OutputStream.Close();
                                }
                            }
                            catch (HttpListenerException) { break; }
                            catch (Exception ex) { Console.WriteLine("Server error: " + ex); }
                        }
                    });
                    serverThread.Start();
                }
                catch (HttpListenerException ex)
                {
                    Console.WriteLine("Could not start mock server: " + ex.Message);
                    listener = null;
                }
            }

            // Prepare fake CRM service and data
            var incidentId = Guid.NewGuid();
            var fakeService = new FakeOrganizationService(incidentId);

            // Load plugin assembly and create PluginConfig/FileLogger via reflection
            // Try to locate built plugin DLL by searching up from the current folder until solution root is found
            string searchRoot = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 10; i++)
            {
                var candidate = System.IO.Path.Combine(searchRoot, "TCCIMDigitalChamberPlugin.slnx");
                if (System.IO.File.Exists(candidate)) break;
                var parent = System.IO.Directory.GetParent(searchRoot);
                if (parent == null) break;
                searchRoot = parent.FullName;
            }
            string[] found = System.IO.Directory.Exists(searchRoot)
                ? System.IO.Directory.GetFiles(searchRoot, "CustomerServiceSync.dll", System.IO.SearchOption.AllDirectories)
                : new string[0];
            if (found.Length == 0)
            {
                Console.WriteLine("Plugin DLL not found under: " + searchRoot);
                if (listener != null) { try { listener.Stop(); } catch { } }
                try { serverThread?.Join(500); } catch { }
                return;
            }
            string pluginPath = found[0];
            Console.WriteLine("Using plugin DLL: " + pluginPath);

            var asm = System.Reflection.Assembly.LoadFrom(pluginPath);
            var cfgType = asm.GetType("TCCIMDigitalChamberPlugin.CustomerServiceSync.PluginConfig");
            var loggerType = asm.GetType("TCCIMDigitalChamberPlugin.CustomerServiceSync.FileLogger");
            var pluginType = asm.GetType("TCCIMDigitalChamberPlugin.CustomerServiceSync.CaseResolvedCrmServiceSync");
            var config = Activator.CreateInstance(cfgType);

            cfgType.GetProperty("BaseUrl").SetValue(config, baseUrl);
            cfgType.GetProperty("ApiKey").SetValue(config, apiKey);
            cfgType.GetProperty("LogFolder").SetValue(config, System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs"));

            var logger = Activator.CreateInstance(loggerType, new object[] { cfgType.GetProperty("LogFolder").GetValue(config) });

            // Invoke private ProcessCase via reflection
            var method = pluginType.GetMethod("ProcessCase", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var instance = Activator.CreateInstance(pluginType);
            try
            {
                method.Invoke(instance, new object[] { fakeService, incidentId, config, logger });
            }
            catch (Exception ex)
            {
                Console.WriteLine("Invocation error: " + ex);
            }

            // Give some time for async ops
            Thread.Sleep(1000);

            if (listener != null)
            {
                try { listener.Stop(); } catch { }
                try { serverThread?.Join(500); } catch { }
            }

            Console.WriteLine("Test complete. Check logs in artifacts or console.");
        }
    }

    // Minimal fake organization service that returns Entities expected by the plugin
    class FakeOrganizationService : IOrganizationService
    {
        private readonly Guid _incidentId;
        public FakeOrganizationService(Guid incidentId) { _incidentId = incidentId; }
        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) { }
        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) { }
        public Guid Create(Entity entity) { return Guid.NewGuid(); }
        public void Delete(string entityName, Guid id) { }
        public Microsoft.Xrm.Sdk.EntityCollection RetrieveMultiple(Microsoft.Xrm.Sdk.Query.QueryBase query) { return new Microsoft.Xrm.Sdk.EntityCollection(); }
        public Entity Retrieve(string entityName, Guid id, Microsoft.Xrm.Sdk.Query.ColumnSet columnSet)
        {
            if (entityName == "incident" && id == _incidentId)
            {
                var e = new Entity("incident") { Id = id };
                e["customerid"] = new EntityReference("contact", Guid.NewGuid());
                e["ownerid"] = new EntityReference("systemuser", Guid.NewGuid());
                e["title"] = "Sample Case Title";
                e["description"] = "Sample description";
                e["createdon"] = DateTime.UtcNow;
                return e;
            }

            if (entityName == "contact")
            {
                var e = new Entity("contact") { Id = id };
                // Use requested sample national id for testing
                e["datam_nationalcode"] = "1381872174";
                e["fullname"] = "John Doe";

                return e;
            }

            return null;
        }
        public OrganizationResponse Execute(OrganizationRequest request) { return null; }
        public void Update(Entity entity) { }
    }
}
