// Licensed to ifak e.V. under one or more agreements.
// ifak e.V. licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ifak.Fast.Mediator.Util;
using Microsoft.Extensions.Logging;
using Workstation.ServiceModel.Ua;
using Workstation.ServiceModel.Ua.Channels;

namespace Ifak.Fast.Mediator.IO.Adapter_OPC_UA;

[Identify("OPC UA")]
public class OPC_UA : AdapterBase
{
    private ApplicationDescription appDescription = new();
    private ICertificateStore? certificateStore;
    private string certificateLocation = "";
    internal ClientSessionChannel? connection;

    private Adapter config = new();
    private AdapterCallback? callback;
    internal Dictionary<string, ItemInfo> mapId2Info = [];

    public override bool SupportsScheduledReading => true;

    private string lastConnectErrMsg = "";
    internal bool excludeUnderscore = true;

    private AlarmManager alarmConnectivity = new(activationDuration: Duration.FromMinutes(5));

    private Duration timeout = Duration.FromSeconds(15);
    private Duration maxAge = Duration.FromSeconds(0); // 0 means always read from down stream device (no caching)
    private bool validateRemoteCertificates = false;
    private EndpointUrlSource endpointUrlSource = EndpointUrlSource.Configured;

    private enum EndpointUrlSource
    {
        Configured, // the configured Address
        Discovered, // the EndpointUrl reported by the server via GetEndpoints
        Combined,   // scheme, host and port of the configured Address, path of the discovered EndpointUrl
    }

    // Auto-creation configuration
    private bool autoCreateDataItems = false;
    private string autoCreateDataItems_RootNode = "Objects";
    private int autoCreateDataItems_MaxDepth = 20;
    private string autoCreateDataItems_ExcludeNamespaces = "0";
    private Duration autoCreateDataItems_BrowseInterval = Duration.FromMinutes(5);
    private HashSet<int> excludedNamespaces = [];

    private string browse_RootId = "";
    private string browse_RootName = "";

    // Auto-discovery components
    private AutoDiscoveryManager? discoveryManager;
    
    private LoggerFactory loggerFactory = new("UA:", LogLevel.Debug);
    private Logger logger = new("UA:", LogLevel.Debug);

    private static readonly Dictionary<string, string> mapSecurityPolicies = new() {
        { "",                                         "" },
        { "Any".ToLowerInvariant(),                   "" },
        { "None".ToLowerInvariant(),                  SecurityPolicyUris.None },
        { "Basic128Rsa15".ToLowerInvariant(),         SecurityPolicyUris.Basic128Rsa15 },
        { "Basic256".ToLowerInvariant(),              SecurityPolicyUris.Basic256 },
        { "Https".ToLowerInvariant(),                 SecurityPolicyUris.Https },
        { "Basic256Sha256".ToLowerInvariant(),        SecurityPolicyUris.Basic256Sha256 },
        { "Aes128_Sha256_RsaOaep".ToLowerInvariant(), SecurityPolicyUris.Aes128_Sha256_RsaOaep },
        { "Aes256_Sha256_RsaPss".ToLowerInvariant(),  SecurityPolicyUris.Aes256_Sha256_RsaPss },
    };

    private static readonly string[] knownConfigSettings = [
        "LogLevel",
        "BrowseRoot_ID",
        "BrowseRoot_Name",
        "ExcludeUnderscoreNodes",
        "Timeout",
        "MaxAge",
        "ValidateRemoteCertificates",
        "EndpointUrlSource",
        "AutoCreateDataItems",
        "AutoCreateDataItems_RootNode",
        "AutoCreateDataItems_MaxDepth",
        "AutoCreateDataItems_ExcludeNamespaces",
        "AutoCreateDataItems_BrowseInterval",
        "PkiDir",
        "Security",
        "SecurityPolicy",
    ];

    private void WarnUnknownConfigSettings() {
        bool anyUnknown = false;
        foreach (NamedValue nv in config.Config) {
            if (knownConfigSettings.Contains(nv.Name)) continue;
            anyUnknown = true;
            string? match = knownConfigSettings.FirstOrDefault(s => string.Equals(s, nv.Name, StringComparison.OrdinalIgnoreCase));
            string hint = match != null ? $" Did you mean '{match}'? (setting names are case sensitive)" : "";
            string details = $"Supported settings: {string.Join(", ", knownConfigSettings)}";
            LogWarn("UnknownConfigSetting", $"Unknown config setting '{nv.Name}' will be ignored.{hint}", details: details);
        }
        if (!anyUnknown) {
            ReturnToNormal("UnknownConfigSetting", "No unknown config settings");
        }
    }

    private static readonly string[] securityPolicies = [
        "Any",
        "None",
        "Basic128Rsa15",
        "Basic256",
        "Https",
        "Basic256Sha256",
        "Aes128_Sha256_RsaOaep",
        "Aes256_Sha256_RsaPss",
    ];

    public override async Task<Group[]> Initialize(Adapter config, AdapterCallback callback, DataItemInfo[] itemInfos) {

        this.config = config;
        this.callback = callback;
        this.alarmConnectivity = new(activationDuration: config.ConnectionRetryTimeout);

        string strLogLevel = config.GetConfigByName("LogLevel", defaultValue: "info").ToLowerInvariant();
        LogLevel logLevel = strLogLevel switch {
            "all" => LogLevel.Trace,
            "trace" => LogLevel.Trace,
            "debug" => LogLevel.Debug,
            "information" => LogLevel.Information,
            "info" => LogLevel.Information,
            "warning" => LogLevel.Warning,
            "warn" => LogLevel.Warning,
            "error" => LogLevel.Error,
            "err" => LogLevel.Error,
            "critical" => LogLevel.Critical,
            _ => LogLevel.Information,
        };

        loggerFactory = new LoggerFactory($"{config.Name}:", logLevel);
        logger = loggerFactory.CreateLogger();

        WarnUnknownConfigSettings();

        browse_RootId = config.GetConfigByName("BrowseRoot_ID", ObjectIds.ObjectsFolder);
        browse_RootName = config.GetConfigByName("BrowseRoot_Name", "Objects");

        string strExcludeUnderscore = config.GetConfigByName("ExcludeUnderscoreNodes", defaultValue: "true").ToLowerInvariant();
        excludeUnderscore = strExcludeUnderscore == "true";

        string strTimeout = config.GetConfigByName("Timeout", defaultValue: "15 s");
        if (!Duration.TryParse(strTimeout, out timeout)) {
            PrintErrorLine($"Invalid value for config parameter 'Timeout': '{strTimeout}'");
        }

        string strMaxAge = config.GetConfigByName("MaxAge", defaultValue: "0 s");
        if (!Duration.TryParse(strMaxAge, out maxAge)) {
            PrintErrorLine($"Invalid value for config parameter 'MaxAge': '{strMaxAge}'");
        }

        string strValidateRemoteCertificates = config.GetConfigByName("ValidateRemoteCertificates", defaultValue: "false").ToLowerInvariant();
        this.validateRemoteCertificates = strValidateRemoteCertificates == "true";

        string strEndpointUrlSource = config.GetConfigByName("EndpointUrlSource", defaultValue: nameof(EndpointUrlSource.Configured));
        if (!Enum.TryParse(strEndpointUrlSource.Trim(), ignoreCase: true, out endpointUrlSource) || !Enum.IsDefined(endpointUrlSource)) {
            string strValues = string.Join(", ", Enum.GetNames<EndpointUrlSource>());
            PrintErrorLine($"Invalid value for config parameter 'EndpointUrlSource': '{strEndpointUrlSource}'. Expected any of: {strValues}. Using default: Configured");
            endpointUrlSource = EndpointUrlSource.Configured;
        }

        // Parse auto-creation configuration
        string strAutoCreateDataItems = config.GetConfigByName("AutoCreateDataItems", defaultValue: "false").ToLowerInvariant();
        this.autoCreateDataItems = strAutoCreateDataItems == "true";

        this.autoCreateDataItems_RootNode = config.GetConfigByName("AutoCreateDataItems_RootNode", defaultValue: "Objects").Trim();

        string strMaxDepth = config.GetConfigByName("AutoCreateDataItems_MaxDepth", defaultValue: "20");
        if (!int.TryParse(strMaxDepth, out this.autoCreateDataItems_MaxDepth) || this.autoCreateDataItems_MaxDepth < 1) {
            PrintErrorLine($"Invalid value for config parameter 'AutoCreateDataItems_MaxDepth': '{strMaxDepth}'. Using default: 20");
            this.autoCreateDataItems_MaxDepth = 20;
        }

        this.autoCreateDataItems_ExcludeNamespaces = config.GetConfigByName("AutoCreateDataItems_ExcludeNamespaces", defaultValue: "0");


        string strBrowseInterval = config.GetConfigByName("AutoCreateDataItems_BrowseInterval", defaultValue: "5 min").Trim();
        if (!Duration.TryParse(strBrowseInterval, out Duration browseInterval)) {
            PrintErrorLine($"Invalid value for config parameter 'AutoCreateDataItems_BrowseInterval': '{strBrowseInterval}'. Using default: 5 min");
            browseInterval = Duration.FromMinutes(5);
        }
        this.autoCreateDataItems_BrowseInterval = browseInterval;

        // Parse excluded namespaces
        this.excludedNamespaces = [];
        string[] nsStrings = this.autoCreateDataItems_ExcludeNamespaces.Split(',');
        foreach (string nsStr in nsStrings) {
            if (int.TryParse(nsStr.Trim(), out int ns)) {
                this.excludedNamespaces.Add(ns);
            }
        }

        const string appName = "Mediator.IO.OPC_UA";
        appDescription = new ApplicationDescription {
            ApplicationName = appName,
            ApplicationUri = $"urn:{Dns.GetHostName()}:{appName}",
            ApplicationType = ApplicationType.Client
        };

        List<DataItem> allDataItems = config.GetAllDataItems();

        this.mapId2Info = allDataItems.Where(di => !string.IsNullOrEmpty(di.Address)).ToDictionary(
           item => /* key */ item.ID,
           item => /* val */ new ItemInfo(item.ID, item.Name, item.Type, item.Dimension, item.Address));

        PrintLine($"Address: {config.Address}");

        await TryConnect(reportFailureImmediatelly: true);

        // Initialize auto-discovery if enabled
        if (autoCreateDataItems) {
            
            this.discoveryManager = new AutoDiscoveryManager(
                this,
                autoCreateDataItems_RootNode,
                autoCreateDataItems_MaxDepth,
                autoCreateDataItems_BrowseInterval,
                excludedNamespaces,
                callback,
                logger);

            _ = discoveryManager.StartAsync();

            PrintLine($"Auto-creation enabled: Root={autoCreateDataItems_RootNode}, MaxDepth={autoCreateDataItems_MaxDepth}, ExcludeNS=[{autoCreateDataItems_ExcludeNamespaces}]");
        }

        return [];
    }

    internal async Task<bool> TryConnect(bool reportFailureImmediatelly = false) {

        if (connection != null) {
            return true;
        }

        if (string.IsNullOrEmpty(config.Address)) {
            lastConnectErrMsg = "No address configured";
            return false;
        }

        try {

            if (certificateStore == null) {

                var pkiPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ifakFAST.IO.OPC_UA",
                    "pki");

                const string Config_PkiDir = "PkiDir";

                if (config.Config.Any(nv => nv.Name == Config_PkiDir)) {
                    pkiPath = Path.GetFullPath(config.Config.First(nv => nv.Name == Config_PkiDir).Value.Trim());
                }

                Console.WriteLine($"Location of OPC UA certificate store: {pkiPath}");

                certificateStore = new DirectoryStore(pkiPath, acceptAllRemoteCertificates: !validateRemoteCertificates, createLocalCertificateIfNotExist: true);
                certificateLocation = Path.Combine(pkiPath, "own", "certs");
            }

            // "SecurityPolicy" is accepted as alias for "Security" (the latter takes precedence if both are given):
            string secSettingName = config.Config.Any(nv => nv.Name == "Security") || !config.Config.Any(nv => nv.Name == "SecurityPolicy") ? "Security" : "SecurityPolicy";
            string sec = config.GetConfigByName(secSettingName, defaultValue: "None").ToLowerInvariant();

            if (!mapSecurityPolicies.ContainsKey(sec)) {
                string strKeys = string.Join(", ", securityPolicies);
                throw new Exception($"Invalid value for config setting '{secSettingName}': {sec}. Expected any of: {strKeys}");
            }

            IUserIdentity identity = GetIdentity();

            // Print discovery details on the initial connect attempt, and on every retry if LogLevel is Debug (avoids flooding the log on retries):
            bool printDiscoveryDetails = reportFailureImmediatelly || logger.IsEnabled(LogLevel.Debug);
            Action<string> printDiscoveryLine = printDiscoveryDetails ? PrintLine : _ => { };
            EndpointDescription endpoint = await DiscoverEndpoint(config.Address, mapSecurityPolicies[sec], identity, printDiscoveryLine);

            ClientSessionChannelOptions opts = new() {
                TimeoutHint = (uint)timeout.TotalMilliseconds,
            };

            var channel = new MyUaChannel(
                        localDescription: appDescription,
                        certificateStore: certificateStore,
                        userIdentity: identity,
                        remoteEndpoint: endpoint,
                        loggerFactory: loggerFactory,
                        options: opts);

            await channel.OpenAsync();

            this.connection = channel;
            lastConnectErrMsg = "";

            PrintLine($"Connected to OPC UA server at {channel.RemoteEndpoint.EndpointUrl}. Timeout: {timeout}, MaxAge: {maxAge}");

            ItemInfo[] nodesNeedingResolve = mapId2Info.Values.Where(n => n.Node == null).ToArray();
            if (nodesNeedingResolve.Length > 0) {

                PrintLine($"Resolving node ids for {nodesNeedingResolve.Length} items...");

                TranslateBrowsePathsToNodeIdsRequest req = new TranslateBrowsePathsToNodeIdsRequest() {
                    BrowsePaths = nodesNeedingResolve.Select(n => new BrowsePath() {
                        StartingNode = n.StartingNode,
                        RelativePath = n.RelativePath
                    }).ToArray()
                };
                TranslateBrowsePathsToNodeIdsResponse resp = await connection.TranslateBrowsePathsToNodeIdsAsync(req);

                if (resp.Results == null || resp.Results.Length != nodesNeedingResolve.Length) {
                    LogWarn("Mismatch", "TranslateBrowsePathsToNodeIds failed");
                }
                else {
                    for (int i = 0; i < resp.Results.Length; ++i) {
                        BrowsePathResult? x = resp.Results[i];
                        if (x != null && StatusCode.IsGood(x.StatusCode) && x.Targets != null && x.Targets.Length > 0) {
                            BrowsePathTarget? target = x.Targets[0];
                            if (target != null && target.TargetId != null) {
                                NodeId id = target.TargetId.NodeId;
                                nodesNeedingResolve[i].Node = id;
                                PrintLine($"Resolved item '{nodesNeedingResolve[i].Name}' => {id}");
                            }
                            else {
                                PrintLine($"Could not resolve item '{nodesNeedingResolve[i].Name}': StatusCode: {x.StatusCode}");
                            }
                        }
                        else {
                            string statusCode = x == null ? "?" : x.StatusCode.ToString();
                            PrintLine($"Could not resolve item '{nodesNeedingResolve[i].Name}': StatusCode: {statusCode}");
                        }
                    }
                }
            }
            alarmConnectivity.ReturnToNormal();
            ReturnToNormal("OpenChannel", $"Connected to OPC UA server '{config.Address}'", connectionUp: true);
            return true;
        }
        catch (Exception exp) {
            Exception baseExp = exp.GetBaseException() ?? exp;
            lastConnectErrMsg = baseExp.Message;
            string msg = $"No connection to OPC UA server '{config.Address}': {baseExp.Message}";
            if (reportFailureImmediatelly || alarmConnectivity.OnWarning(msg)) {
                LogWarn("OpenChannel", msg, dataItem: null, connectionDown: true);
            }
            await CloseChannel();
            return false;
        }
    }

    private static string PolicyName(string? uri) => string.IsNullOrEmpty(uri) ? "Any" : uri[(uri.LastIndexOf('#') + 1)..];

    // Performs the endpoint discovery ourselves instead of letting ClientSessionChannel do it,
    // so that we can drop the user token policies not matching the identity type in use.
    // Otherwise ClientSessionChannel compares the server certificate from GetEndpoints with the one
    // from CreateSession as soon as ANY token policy requires security, even for anonymous login
    // on a None endpoint. Some servers (e.g. Python asyncua without certificate) return null in one
    // and an empty ByteString in the other, which fails with "Server did not return the same certificate
    // used to create the channel".
    private async Task<EndpointDescription> DiscoverEndpoint(string endpointUrl, string securityPolicyUri, IUserIdentity identity, Action<string> printLine) {

        EndpointDescription[] endpoints = await GetEndpoints(endpointUrl, printLine);
        if (endpoints.Length == 0) {
            throw new Exception($"'{endpointUrl}' returned no endpoints.");
        }

        UserTokenType tokenType = identity switch {
            AnonymousIdentity => UserTokenType.Anonymous,
            UserNameIdentity => UserTokenType.UserName,
            X509Identity => UserTokenType.Certificate,
            _ => UserTokenType.IssuedToken,
        };

        EndpointDescription[] endpointsMatchingPolicy = endpoints
            .Where(e => string.IsNullOrEmpty(securityPolicyUri) || e.SecurityPolicyUri == securityPolicyUri) // empty = Any
            .ToArray();

        if (endpointsMatchingPolicy.Length == 0) {
            string available = string.Join(", ", endpoints.Select(e => PolicyName(e.SecurityPolicyUri)).Distinct());
            throw new Exception($"'{endpointUrl}' returned no endpoint for the requested security policy '{PolicyName(securityPolicyUri)}'. Available: {available}");
        }

        // Endpoints may differ in the accepted login types, so select only among those accepting ours:
        EndpointDescription? selected = endpointsMatchingPolicy
            .Where(e => CleanNulls(e.UserIdentityTokens).Any(t => t.TokenType == tokenType))
            .OrderBy(e => e.SecurityLevel)
            .LastOrDefault();

        if (selected == null) {
            string available = string.Join(", ", endpoints.Select(e =>
                $"{PolicyName(e.SecurityPolicyUri)}/{e.SecurityMode}: {string.Join("|", CleanNulls(e.UserIdentityTokens).Select(t => t.TokenType).Distinct())}"));
            throw new Exception($"'{endpointUrl}' returned no endpoint with security policy '{PolicyName(securityPolicyUri)}' accepting login type '{tokenType}'. Available: {available}");
        }

        // Print index of selected endpoint for debugging purposes:
        int selectedIndex = Array.IndexOf(endpoints, selected);
        printLine($"Selected endpoint number: {selectedIndex+1}");

        string sessionUrl;
        if (endpointUrlSource == EndpointUrlSource.Configured) {
            sessionUrl = endpointUrl;
            printLine($"Using configured address as session url ({sessionUrl}) because config setting EndpointUrlSource = 'Configured'");
        }
        else if (endpointUrlSource == EndpointUrlSource.Discovered) {

            if (string.IsNullOrEmpty(selected.EndpointUrl)) {
                sessionUrl = endpointUrl;
                printLine($"Using configured address as session url ({sessionUrl}) because config setting EndpointUrlSource = 'Discovered' but the discovered endpoint url is empty");
            }
            else {
                sessionUrl = selected.EndpointUrl;
                printLine($"Using discovered address as session url ({sessionUrl}) because config setting EndpointUrlSource = 'Discovered'");
            }
        }
        else if (endpointUrlSource == EndpointUrlSource.Combined) {

            // The server may report a host name not reachable by us (e.g. Ignition setting "Endpoint Addresses").
            // Combined keeps host and port of the configured address, but takes the path of the session endpoint
            // (e.g. Ignition: discovery at opc.tcp://host:62541/discovery, session at opc.tcp://host:62541).

            string? replaced = ReplaceUrlAuthority(selected.EndpointUrl, endpointUrl);
            if (replaced != null) {
                sessionUrl = replaced;
                printLine($"Using combined address as session url ({sessionUrl}) because config setting EndpointUrlSource = 'Combined'");
            }
            else {
                sessionUrl = endpointUrl;
                printLine($"Using configured address as session url ({sessionUrl}) because config setting EndpointUrlSource = 'Combined' but the discovered endpoint url ({selected.EndpointUrl}) cannot be combined with the configured address");
            }
        }
        else {
            throw new Exception($"Unexpected EndpointUrlSource: {endpointUrlSource}");
        }

        return new EndpointDescription {
            EndpointUrl = sessionUrl,
            Server = selected.Server,
            ServerCertificate = selected.ServerCertificate,
            SecurityMode = selected.SecurityMode,
            SecurityPolicyUri = selected.SecurityPolicyUri,
            UserIdentityTokens = CleanNulls(selected.UserIdentityTokens).Where(t => t.TokenType == tokenType).ToArray(),
            TransportProfileUri = selected.TransportProfileUri,
            SecurityLevel = selected.SecurityLevel,
        };
    }

    private async Task<EndpointDescription[]> GetEndpoints(string endpointUrl, Action<string> printLine) {
        var getEndpointsRequest = new GetEndpointsRequest {
            EndpointUrl = endpointUrl,
            ProfileUris = [TransportProfileUris.UaTcpTransport]
        };

        printLine($"Discovering OPC UA endpoints at '{endpointUrl}'...");

        TimeSpan discoveryTimeout = TimeSpan.FromMilliseconds(timeout.TotalMilliseconds) + DiscoveryConnectAllowance;
        GetEndpointsResponse response;
        try {
            response = await DiscoveryRequestAsync<GetEndpointsResponse>(endpointUrl, getEndpointsRequest, discoveryTimeout, timeoutHint: (uint)timeout.TotalMilliseconds);
        }
        catch (TimeoutException exp) {
            printLine(exp.Message);
            throw;
        }

        EndpointDescription[] endpoints = CleanNulls(response.Endpoints).ToArray();

        printLine($"Found {endpoints.Length} OPC UA endpoints at '{endpointUrl}':");

        // Print each endpoint for debugging purposes:
        for (int i = 0; i < endpoints.Length; i++) {
            EndpointDescription e = endpoints[i];
            string tokenTypes = string.Join("|", CleanNulls(e.UserIdentityTokens).Select(t => t.TokenType).Distinct());
            string certificate = e.ServerCertificate is null ? "null" : $"{e.ServerCertificate.Length} bytes";
            printLine($" -> Endpoint {(i+1)}: {e.EndpointUrl}, SecurityMode: {e.SecurityMode}, SecurityPolicy: {PolicyName(e.SecurityPolicyUri)}, UserTokenTypes: {tokenTypes}, ServerCertificate: {certificate}");
        }

        return endpoints;
    }

    // Added to the configured Timeout to obtain the total time allowed for a discovery request.
    // Covers the TCP connect, which is limited to 5 s by Workstation.UaClient (UaTcpConnectionProvider.ConnectTimeout).
    // A responsive server completes the whole discovery request within milliseconds.
    private static readonly TimeSpan DiscoveryConnectAllowance = TimeSpan.FromSeconds(5);

    // Replacement for DiscoveryService.GetEndpointsAsync and DiscoveryService.FindServersAsync of Workstation.UaClient.
    // These open the channel without a cancellation token, and UaClientConnection.OpenAsync then waits for the
    // server's ACK to the HELLO message without any timeout. A server that still accepts TCP connections but
    // no longer answers (e.g. hung server application) blocks the call forever, and with it all reading of
    // this adapter, because ReadDataItems awaits TryConnect.
    // Here, the whole request is limited by a timeout, and when it expires the channel is aborted, which closes the socket.
    private async Task<TResponse> DiscoveryRequestAsync<TResponse>(string endpointUrl, IServiceRequest request, TimeSpan timeout, uint timeoutHint) where TResponse : class, IServiceResponse {

        var channel = new ClientSecureChannel(
            localDescription: new ApplicationDescription { ApplicationName = nameof(DiscoveryService) },
            certificateStore: null,
            remoteEndpoint: new EndpointDescription {
                EndpointUrl = endpointUrl,
                SecurityMode = MessageSecurityMode.None,
                SecurityPolicyUri = SecurityPolicyUris.None,
            },
            loggerFactory: loggerFactory,
            options: new ClientSecureChannelOptions { TimeoutHint = timeoutHint });

        using var cts = new CancellationTokenSource(timeout);
        CancellationToken token = cts.Token;

        try {

            await channel.OpenAsync(token).WaitAsync(token);
            IServiceResponse response = await channel.RequestAsync(request, token).WaitAsync(token);

            try {
                await channel.CloseAsync(token).WaitAsync(token);
            }
            catch (Exception) {
                await AbortChannel(channel); // we have the response already, just make sure the socket gets closed
            }

            return response as TResponse ?? throw new Exception($"Unexpected response type '{response.GetType().Name}' from '{endpointUrl}'");
        }
        catch (Exception) when (token.IsCancellationRequested) {
            await AbortChannel(channel);
            throw new TimeoutException($"Discovery request to '{endpointUrl}' timed out after {timeout.TotalSeconds:0.#} s");
        }
        catch (Exception) {
            await AbortChannel(channel);
            throw;
        }
    }

    private static async Task AbortChannel(ClientSecureChannel channel) {
        try {
            await channel.AbortAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception) { }
    }

    // Returns url with scheme and authority (host:port) taken from authorityUrl, or null if not possible.
    // String based instead of System.Uri to leave the path exactly as reported by the server.
    private static string? ReplaceUrlAuthority(string? url, string authorityUrl) {

        static (string scheme, string authority, string rest)? Split(string? s) {
            if (s == null) return null;
            int idxScheme = s.IndexOf("://", StringComparison.Ordinal);
            if (idxScheme <= 0) return null;
            int start = idxScheme + 3;
            int idxPath = s.IndexOf('/', start);
            string authority = idxPath < 0 ? s[start..] : s[start..idxPath];
            string rest = idxPath < 0 ? "" : s[idxPath..];
            if (authority.Length == 0) return null;
            return (s[..idxScheme], authority, rest);
        }

        var target = Split(url);
        var source = Split(authorityUrl);
        if (target == null || source == null) return null;
        if (!string.Equals(target.Value.scheme, source.Value.scheme, StringComparison.OrdinalIgnoreCase)) return null;

        return $"{source.Value.scheme}://{source.Value.authority}{target.Value.rest}";
    }

    private IUserIdentity GetIdentity() {
        if (config.Login.HasValue) {
            return new UserNameIdentity(config.Login.Value.UserName, config.Login.Value.Password);
        }
        else {
            return new AnonymousIdentity();
        }
    }

    private static IEnumerable<T> CleanNulls<T>(IEnumerable<T?>? items) where T : class {
        if (items == null) {
            yield break;
        }
        foreach (var item in items) {
            if (item != null) {
                yield return item;
            }
        }
    }

    private async Task CloseChannel() {
        ClientSessionChannel? connection = this.connection;
        if (connection == null) return;
        this.connection = null;
        try {
            await connection.CloseAsync();
        }
        catch (Exception) { }
    }

    public override async Task Shutdown() {
        try {
            discoveryManager?.Stop();
            await CloseChannel();
        }
        catch (Exception) { }
    }

    //private bool readExceptionWarning = false;
    //private bool writeExceptionWarning = false;

    private Timestamp lastReadDurationTimestamp = Timestamp.Now;

    public override async Task<VTQ[]> ReadDataItems(string group, IList<ReadRequest> items, Duration? timeout) {

        bool connected = await TryConnect();
        if (!connected || connection == null) {

            if (!alarmConnectivity.IsActivated) {
                return items.Select(it => it.LastValue).ToArray();
            }
            else {
                return BadVTQsFromLastValue(items);
            }
        }

        var readHelper = new ReadManager<ReadValueId, Workstation.ServiceModel.Ua.DataValue>(items, request => {
            NodeId node = mapId2Info[request.ID].Node ?? NodeId.Null;
            return new ReadValueId { AttributeId = AttributeIds.Value, NodeId = node };
        });
        ReadValueId[] dataItemsToRead = readHelper.GetRefs();

        try {

            VTQ[] result;

            if (dataItemsToRead.Length > 0) {

                var readRequest = new Workstation.ServiceModel.Ua.ReadRequest {
                    MaxAge = maxAge.TotalMilliseconds,
                    NodesToRead = dataItemsToRead,
                    TimestampsToReturn = TimestampsToReturn.Source,
                };

                var now = Timestamp.Now;
                var sw = System.Diagnostics.Stopwatch.StartNew();

                ReadResponse readResponse = await connection.ReadAsync(readRequest);

                sw.Stop();
                if (now >= lastReadDurationTimestamp + Duration.FromSeconds(1)) {
                    lastReadDurationTimestamp = now;
                    double duration = sw.Elapsed.TotalMilliseconds;
                    var vtq = VTQ.Make(duration, now, Quality.Good);
                    callback?.Notify_AdapterVarUpdate(AdapterVar.LastInnerReadDuration, vtq);
                }

                readHelper.SetAllResults(readResponse.Results, (vv, request) => MakeVTQ(vv, request.LastValue, request.ID));
                result = readHelper.values;
            }
            else {
                result = readHelper.values;
            }

            //if (readExceptionWarning) {
            //    readExceptionWarning = false;
            //    ReturnToNormal("UAReadExcept", "ReadDataItems successful again");
            //}

            return result;
        }
        catch (Exception exp) {
            Exception e = exp.GetBaseException() ?? exp;
            //readExceptionWarning = true;
            //LogWarn("UAReadExcept", $"Read exception: {e.Message}", details: e.ToString());
            PrintErrorLine($"Read exception (closing connection, returning last values): {e.Message}");
            Task ignored = CloseChannel();
            return items.Select(it => it.LastValue).ToArray(); // Exception is most likely due to connection failure, just return last values
        }
    }

    private VTQ MakeVTQ(Workstation.ServiceModel.Ua.DataValue readRes, VTQ lastValue, string dataItemID) {
        var t = Timestamp.FromDateTime(readRes.SourceTimestamp);
        try {
            var q = MapQuality(readRes.StatusCode);
            var v = MakeDataValue(readRes.Variant, lastValue.V);
            return new VTQ(t, q, v);
        }
        catch (Exception exp) {
            string name = mapId2Info.ContainsKey(dataItemID) ? mapId2Info[dataItemID].Name : dataItemID;
            LogWarn("ReadConvertFailed", $"Converting read result of '{name}' failed.", dataItemID, exp.Message);
            return new VTQ(t, Quality.Bad, lastValue.V);
        }
    }

    private static DataValue MakeDataValue(Variant v, DataValue lastValue) {

        bool array = v.ArrayDimensions != null && v.ArrayDimensions.Length > 0;

        switch (v.Type) {
            case VariantType.Float:

                if (array)
                    return DataValue.FromFloatArray((float[]?)v);
                else
                    return DataValue.FromFloat((float)v);

            case VariantType.Double:

                if (array)
                    return DataValue.FromDoubleArray((double[]?)v);
                else
                    return DataValue.FromDouble((double)v);

            case VariantType.Boolean:

                if (array)
                    return DataValue.FromBoolArray((bool[]?)v);
                else
                    return DataValue.FromBool((bool)v);

            case VariantType.Int64:

                if (array)
                    return DataValue.FromLongArray((long[]?)v);
                else
                    return DataValue.FromLong((long)v);

            case VariantType.UInt64:

                if (array)
                    return DataValue.FromULongArray((ulong[]?)v);
                else
                    return DataValue.FromULong((ulong)v);

            case VariantType.Int32:

                if (array)
                    return DataValue.FromIntArray((int[]?)v);
                else
                    return DataValue.FromInt((int)v);

            case VariantType.UInt32:

                if (array)
                    return DataValue.FromUIntArray((uint[]?)v);
                else
                    return DataValue.FromUInt((uint)v);

            case VariantType.Int16:

                if (array)
                    return DataValue.FromShortArray((short[]?)v);
                else
                    return DataValue.FromShort((short)v);

            case VariantType.UInt16:

                if (array)
                    return DataValue.FromUShortArray((ushort[]?)v);
                else
                    return DataValue.FromUShort((ushort)v);

            case VariantType.SByte:

                if (array)
                    return DataValue.FromSByteArray((sbyte[]?)v);
                else
                    return DataValue.FromSByte((sbyte)v);

            case VariantType.Byte:

                if (array)
                    return DataValue.FromByteArray((byte[]?)v);
                else
                    return DataValue.FromByte((byte)v);

            case VariantType.String:

                if (array)
                    return DataValue.FromStringArray((string[]?)v);
                else
                    return DataValue.FromString((string?)v);

            case VariantType.Null: return lastValue;

            case VariantType.DateTime:
                if (array) {
                    DateTime[]? theArr = (DateTime[]?)v;
                    Timestamp[]? timestamps = theArr == null ? null : theArr.Select(Timestamp.FromDateTime).ToArray();
                    return DataValue.FromTimestampArray(timestamps);
                }
                else {
                    return DataValue.FromTimestamp(Timestamp.FromDateTime((DateTime)v));
                }

            case VariantType.Guid:
            case VariantType.ByteString:
            case VariantType.XmlElement:
            case VariantType.NodeId:
            case VariantType.ExpandedNodeId:
            case VariantType.StatusCode:
            case VariantType.QualifiedName:
            case VariantType.LocalizedText:
            case VariantType.ExtensionObject:
            case VariantType.DataValue:
            case VariantType.Variant:
            case VariantType.DiagnosticInfo:
            default:
                throw new Exception($"Type {v.Type} not implemented");
        }
    }

    private static Quality MapQuality(StatusCode sc) {
        if (StatusCode.IsGood(sc)) return Quality.Good;
        if (StatusCode.IsBad(sc)) return Quality.Bad;
        return Quality.Uncertain;
    }

    private Timestamp lastWriteDurationTimestamp = Timestamp.Now;

    public override async Task<WriteDataItemsResult> WriteDataItems(string group, IList<DataItemValue> values, Duration? timeout) {

        int N = values.Count;

        bool connected = await TryConnect();
        if (!connected || connection == null) {
            var failed = new FailedDataItemWrite[N];
            for (int i = 0; i < N; ++i) {
                DataItemValue request = values[i];
                failed[i] = new FailedDataItemWrite(request.ID, "No connection to OPC UA server", noConnection: true);
            }
            return WriteDataItemsResult.Failure(failed);
        }

        List<FailedDataItemWrite>? listFailed = null;

        var dataItemsToWrite = new List<WriteValue>(N);
        var usedDataItemIDs = new List<string>(N);

        for (int i = 0; i < N; ++i) {
            DataItemValue request = values[i];
            string id = request.ID;
            if (mapId2Info.ContainsKey(id)) {
                ItemInfo info = mapId2Info[request.ID];
                NodeId di = info.Node ?? NodeId.Null;
                try {
                    //if (!di.IsWriteable) throw new Exception($"OPC item '{di.Name}' is not writeable");
                    dataItemsToWrite.Add(MakeWriteValue(di, request.Value.V, info.Type, info.Dimension));
                    usedDataItemIDs.Add(id);
                }
                catch (Exception exp) {
                    listFailed ??= [];
                    listFailed.Add(new FailedDataItemWrite(id, exp.Message));
                }
            }
            else {
                listFailed ??= [];
                listFailed.Add(new FailedDataItemWrite(id, $"No writeable data item with id '{id}' found."));
            }
        }

        try {

            if (dataItemsToWrite.Count > 0) {
                WriteRequest req = new() {
                    NodesToWrite = dataItemsToWrite.ToArray()
                };

                var now = Timestamp.Now;
                var sw = System.Diagnostics.Stopwatch.StartNew();

                WriteResponse resp = await connection.WriteAsync(req);

                sw.Stop();
                if (now >= lastWriteDurationTimestamp + Duration.FromSeconds(1)) {
                    lastWriteDurationTimestamp = now;
                    double duration = sw.Elapsed.TotalMilliseconds;
                    var vtq = VTQ.Make(duration, now, Quality.Good);
                    callback?.Notify_AdapterVarUpdate(AdapterVar.LastInnerWriteDuration, vtq);
                }

                if (resp.Results is not null && resp.Results.Length == dataItemsToWrite.Count) {
                    StatusCode[] results = resp.Results;
                    for (int i = 0; i < results.Length; ++i) {
                        StatusCode sc = results[i];
                        if (StatusCode.IsBad(sc)) {
                            listFailed ??= new List<FailedDataItemWrite>();
                            listFailed.Add(new FailedDataItemWrite(usedDataItemIDs[i], GetErrorDescriptionFromStatusCode(sc)));
                        }
                    }
                }

                //if (writeExceptionWarning) {
                //    writeExceptionWarning = false;
                //    ReturnToNormal("UAWriteExcept", "WriteDataItems successful again");
                //}
            }
        }
        catch (Exception exp) {
            Exception e = exp.GetBaseException() ?? exp;
            //writeExceptionWarning = true;
            //LogWarn("UAWriteExcept", $"Write exception: {e.Message}", details: e.ToString());
            PrintErrorLine($"Write exception (closing connection): {e.Message}");
            _ = CloseChannel();
            foreach (string id in usedDataItemIDs) {
                listFailed ??= new List<FailedDataItemWrite>();
                listFailed.Add(new FailedDataItemWrite(id, e.Message, noConnection: true));
            }
        }

        if (listFailed == null)
            return WriteDataItemsResult.OK;
        else
            return WriteDataItemsResult.Failure(listFailed.ToArray());
    }

    private static readonly Dictionary<uint, string> statusCodeDictionary = new() {
        {0x804D0000, "BrowseDirectionInvalid"},
        {0x80600000, "BrowseNameInvalid"},
        {0x80480000, "ContentFilterInvalid"},
        {0x804A0000, "ContinuationPointInvalid"},
        {0x80380000, "DataEncodingInvalid"},
        {0x80390000, "DataEncodingUnsupported"},
        {0x80470000, "EventFilterInvalid"},
        {0x80450000, "FilterNotAllowed"},
        {0x80490000, "FilterOperandInvalid"},
        {0x80710000, "HistoryOperationInvalid"},
        {0x80720000, "HistoryOperationUnsupported"},
        {0x80360000, "IndexRangeInvalid"},
        {0x80370000, "IndexRangeNoData"},
        {0x80430000, "MonitoredItemFilterInvalid"},
        {0x80440000, "MonitoredItemFilterUnsupported"},
        {0x80420000, "MonitoredItemIdInvalid"},
        {0x80410000, "MonitoringModeInvalid"},
        {0x80310000, "NoCommunication"},
        {0x804B0000, "NoContinuationPoints"},
        {0x805F0000, "NodeClassInvalid"},
        {0x80330000, "NodeIdInvalid"},
        {0x80340000, "NodeIdUnknown"},
        {0x80690000, "NoDeleteRights"},
        {0x804E0000, "NodeNotInView"},
        {0x803E0000, "NotFound"},
        {0x80400000, "NotImplemented"},
        {0x803A0000, "NotReadable"},
        {0x803D0000, "NotSupported"},
        {0x803B0000, "NotWritable"},
        {0x803F0000, "ObjectDeleted"},
        {0x803C0000, "OutOfRange"},
        {0x804C0000, "ReferenceTypeIdInvalid"},
        {0x80640000, "SourceNodeIdInvalid"},
        {0x80460000, "StructureMissing"},
        {0x80650000, "TargetNodeIdInvalid"},
        {0x80630000, "TypeDefinitionInvalid"},
        {0x80740000, "TypeMismatch"},
        {0x80320000, "WaitingForInitialData"}
    };

    private static string GetErrorDescriptionFromStatusCode(StatusCode statusCode) {
        statusCodeDictionary.TryGetValue((uint)statusCode, out string? description);
        return description ?? statusCode.ToString();
    }

    private static WriteValue MakeWriteValue(NodeId item, DataValue value, DataType type, int dimension) {

        object? v = value.GetValue(type, dimension);
        var dv = new Workstation.ServiceModel.Ua.DataValue(v);

        return new WriteValue() {
            NodeId = item,
            AttributeId = AttributeIds.Value,
            Value = dv
        };
    }

    private const string LocalDiscoveryServerUrl = "opc.tcp://localhost:4840";

    // Returns the discovery URLs of all servers registered at the Local Discovery Server (LDS) of this machine.
    public override async Task<string[]> BrowseAdapterAddress() {

        var request = new FindServersRequest {
            EndpointUrl = LocalDiscoveryServerUrl,
        };

        try {
            const uint timeoutHint = 5000;
            TimeSpan findTimeout = TimeSpan.FromMilliseconds(timeoutHint) + DiscoveryConnectAllowance;
            FindServersResponse response = await DiscoveryRequestAsync<FindServersResponse>(LocalDiscoveryServerUrl, request, findTimeout, timeoutHint);

            string[] urls = CleanNulls(response.Servers)
                .Where(s => s.ApplicationType != ApplicationType.DiscoveryServer) // skip the LDS itself
                .SelectMany(s => CleanNulls(s.DiscoveryUrls))
                .Where(url => url.StartsWith("opc.tcp://", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .ToArray();

            PrintLine($"Found {urls.Length} OPC UA servers registered at local discovery server '{LocalDiscoveryServerUrl}'.");
            return urls;
        }
        catch (Exception exp) {
            Exception e = exp.GetBaseException();
            PrintLine($"Failed to find OPC UA servers via local discovery server '{LocalDiscoveryServerUrl}': {e.Message}");
            return [];
        }
    }

    private string[]? cachedBrowseResult = null;
    private Timestamp? cacheTime = null;
    private const int CacheTimeMinutes = 30;

    public override async Task<string[]> BrowseDataItemAddress(string? idOrNull) {

        if (connection == null) {
            return new string[0];
        }

        if (cachedBrowseResult != null && cacheTime.HasValue && Timestamp.Now - cacheTime.Value < Duration.FromMinutes(CacheTimeMinutes)) {
            PrintLine("Returning cached browse result.");
            return cachedBrowseResult;
        }

        cachedBrowseResult = null;
        cacheTime = null;

        var result = new List<BrowseNode>();

        NodeId objectsID = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(browse_RootId), connection.NamespaceUris);
        var objects = new BrowseNode(objectsID, new QualifiedName(browse_RootName));

        //NodeId viewsID = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(ObjectIds.ViewsFolder), connection.NamespaceUris);
        //var views = new BrowseNode(viewsID, new QualifiedName("Views"));
        var set = new HashSet<BrowseNode>();

        if (logger.IsEnabled(LogLevel.Debug)) {
            logger.LogDebug("BrowseDataItemAddress: Starting to browse entire tree from root node: {RootID} ({RootBrowseName})", objects.ID, objects.BrowseName);
        }

        var sw = Stopwatch.StartNew();
        await BrowseEntireTree(objects, result, set);
        sw.Stop();

        //await BrowseEntireTree(views, result);

        string[] ids = new string[result.Count];
        for (int i = 0; i < result.Count; ++i) {
            ids[i] = result[i].ToString();
        }

        if (ids.Length > 0) {
            Task _ = File.WriteAllLinesAsync("Browse_OPC_UA.txt", ids);
        }

        if (sw.Elapsed > TimeSpan.FromSeconds(5)) {
            PrintLine($"Caching browse result for {CacheTimeMinutes} minutes.");
            cachedBrowseResult = ids;
            cacheTime = Timestamp.Now;
        }
        else {
            PrintLine($"Completed browsing in {Math.Round(sw.Elapsed.TotalMilliseconds)} ms. No caching of browse result.");
        }

        return ids;
    }

    public override async Task<BrowseDataItemsResult> BrowseDataItems() {

        string clientCertificate = GetCertificate(certificateLocation);

        if (connection == null) {
            string endpoint = config.Address ?? "";
            string msg = $"No connection to OPC UA server '{endpoint}': " + lastConnectErrMsg;
            return new BrowseDataItemsResult(
                supportsBrowsing: true,
                browsingError: msg,
                items: [],
                clientCertificate: clientCertificate);
        }

        NodeId objectsID = ExpandedNodeId.ToNodeId(ExpandedNodeId.Parse(browse_RootId), connection.NamespaceUris);
        BrowseNode objects = new BrowseNode(objectsID, new QualifiedName(browse_RootName));

        var result = new List<BrowseNode>();
        var set = new HashSet<BrowseNode>();

        if (logger.IsEnabled(LogLevel.Debug)) {
            logger.LogDebug("BrowseDataItems: Starting to browse entire tree from root node: {RootID} ({RootBrowseName})", objects.ID, objects.BrowseName);
        }

        await BrowseEntireTree(objects, result, set);

        var items = result.Select(MakeDataItemBrowseInfo).ToArray();
        return new BrowseDataItemsResult(
                supportsBrowsing: true,
                browsingError: "",
                items: items,
                clientCertificate: clientCertificate);
    }

    private static string GetCertificate(string certificateLocation) {
        if (Directory.Exists(certificateLocation)) {
            string[] files = Directory.GetFiles(certificateLocation, "*.crt");
            string? latestFile = null;
            DateTime latestTime = DateTime.MinValue;
            foreach (string file in files) {
                FileInfo fi = new FileInfo(file);
                DateTime t = fi.CreationTimeUtc;
                if (t > latestTime) {
                    latestTime = t;
                    latestFile = file;
                }
            }
            if (latestFile != null) {
                string path = Path.Combine(certificateLocation, latestFile);
                return File.ReadAllText(path, Encoding.UTF8);
            }
        }
        return "";
    }

    private static DataItemBrowseInfo MakeDataItemBrowseInfo(BrowseNode n) {

        var list = new List<BrowseNode>();
        BrowseNode.BuildPath(n, list, includeRoot: false);
        string[] path = list.Select(node => node.BrowseName.Name ?? node.BrowseName.ToString()).ToArray();

        return new DataItemBrowseInfo(n.ID.ToString(), path);
    }

    private bool IncludeNode(NodeId id, ReferenceDescription item) {

        if (id.NamespaceIndex == 0) return false;
        if (item.BrowseName == null) return false;
        if (item.BrowseName.Name == null) return false;
        if (excludeUnderscore && item.BrowseName.Name.StartsWith('_')) return false;

        return true;
    }

    private async Task BrowseEntireTree(BrowseNode parent, List<BrowseNode> result, HashSet<BrowseNode> set) {

        var sw = Stopwatch.StartNew();
        var children = await BrowseTree(parent.ID);
        sw.Stop();

        if (children == null || connection == null) return;

        List<ReferenceDescription> allVariables = children.Where(item => item.NodeId != null && item.NodeClass == NodeClass.Variable).ToList();
        List<ReferenceDescription> allObjects   = children.Where(item => item.NodeId != null && item.NodeClass == NodeClass.Object).ToList();

        if (logger.IsEnabled(LogLevel.Debug)) {
            logger.LogDebug(
                "BrowseTree found {ObjectsCount} objects and {VariablesCount} variables below node: {ParentID} ({ParentBrowseName}) in {ElapsedMilliseconds} ms",
                                  allObjects.Count, allVariables.Count, parent.ID, parent.BrowseName, Math.Round(sw.Elapsed.TotalMilliseconds));
        }

        int countExcludedVariables = 0;
        foreach (ReferenceDescription item in allVariables) {
            if (item.NodeId == null) continue;
            NodeId id = ExpandedNodeId.ToNodeId(item.NodeId, connection.NamespaceUris);
            if (IncludeNode(id, item)) {
                var nodeVariable = new BrowseNode(id, item.BrowseName!, parent);
                if (!set.Contains(nodeVariable)) {
                    if (logger.IsEnabled(LogLevel.Trace)) {
                        logger.LogTrace("Adding variable node: {NodeID} ({NodeBrowseName})", nodeVariable.ID, nodeVariable.BrowseName);
                    }
                    result.Add(nodeVariable);
                    set.Add(nodeVariable);
                }
            }
            else {
                countExcludedVariables++;
                if (logger.IsEnabled(LogLevel.Trace)) {
                    logger.LogTrace("Excluded variable node: {NodeID} ({NodeBrowseName}) due to filtering (setting ExcludeUnderscoreNodes = {excludeUnderscore})", id, item.BrowseName, excludeUnderscore);
                }
            }
        }

        if (logger.IsEnabled(LogLevel.Debug) && countExcludedVariables > 0) {
            logger.LogDebug("Excluded {Count} variable nodes below node: {ParentID} ({ParentBrowseName}) due to filtering (setting ExcludeUnderscoreNodes = {excludeUnderscore})", countExcludedVariables, parent.ID, parent.BrowseName, excludeUnderscore);
        }

        int countExcludedObjects = 0;
        foreach (ReferenceDescription item in allObjects) {
            if (item.NodeId == null) continue;
            NodeId id = ExpandedNodeId.ToNodeId(item.NodeId, connection.NamespaceUris);
            if (IncludeNode(id, item)) {
                var nodeObject = new BrowseNode(id, item.BrowseName!, parent);
                if (logger.IsEnabled(LogLevel.Trace)) {
                    logger.LogTrace("Browsing object node: {NodeID} ({NodeBrowseName})", nodeObject.ID, nodeObject.BrowseName);
                }
                await BrowseEntireTree(nodeObject, result, set);
            }
            else {
                countExcludedObjects++;
                if (logger.IsEnabled(LogLevel.Trace)) {
                    logger.LogTrace("Excluded object node: {NodeID} ({NodeBrowseName}) due to filtering (setting ExcludeUnderscoreNodes = {excludeUnderscore})", id, item.BrowseName, excludeUnderscore);
                }
            }
        }

        if (logger.IsEnabled(LogLevel.Debug) && countExcludedObjects > 0) {
            logger.LogDebug("Excluded {Count} object below node: {ParentID} ({ParentBrowseName}) due to filtering (setting ExcludeUnderscoreNodes = {excludeUnderscore})", countExcludedObjects, parent.ID, parent.BrowseName, excludeUnderscore);
        }
    }

    internal async Task<IList<ReferenceDescription>> BrowseTree(NodeId tree) {

        if (connection == null) return new ReferenceDescription[0];

        var browseRequest = new BrowseRequest {
            NodesToBrowse = new[] {
                new BrowseDescription {
                    NodeId = tree,
                    ReferenceTypeId = NodeId.Parse(ReferenceTypeIds.HierarchicalReferences),
                    ResultMask = (uint)BrowseResultMask.TargetInfo,
                    NodeClassMask = (uint)NodeClass.Object | (int)NodeClass.Variable,
                    BrowseDirection = BrowseDirection.Forward,
                    IncludeSubtypes = true
                }
            },
            RequestedMaxReferencesPerNode = 1000
        };

        var rds = new List<ReferenceDescription>();
        BrowseResponse browseResponse = await connection.BrowseAsync(browseRequest);
        Workstation.ServiceModel.Ua.BrowseResult[] results = CleanNulls(browseResponse.Results).ToArray();
        rds.AddRange(results.SelectMany(result => CleanNulls(result.References)));

        var continuationPoints = results.Select(br => br.ContinuationPoint).Where(cp => cp != null).ToArray();

        while (continuationPoints.Length > 0 && connection != null) {

            var browseNextRequest = new BrowseNextRequest { ContinuationPoints = continuationPoints, ReleaseContinuationPoints = false };
            var browseNextResponse = await connection.BrowseNextAsync(browseNextRequest);
            Workstation.ServiceModel.Ua.BrowseResult[] nextResults = CleanNulls(browseNextResponse.Results).ToArray();
            rds.AddRange(nextResults.SelectMany(result => CleanNulls(result.References)));
            continuationPoints = nextResults.Select(br => br.ContinuationPoint).Where(cp => cp != null).ToArray();
        }

        return rds;
    }

    private void PrintLine(string msg) {
        logger.LogInformation(msg);
    }

    private void PrintErrorLine(string msg) {
        logger.LogError(msg);
    }

    private void LogWarn(string type, string msg, string? dataItem = null, string? details = null, bool connectionDown = false) {

        var ae = new AdapterAlarmOrEvent() {
            Time = Timestamp.Now,
            Severity = Severity.Warning,
            Connection = connectionDown,
            Type = type,
            Message = msg,
            Details = details ?? "",
            AffectedDataItems = string.IsNullOrEmpty(dataItem) ? [] : [dataItem]
        };

        callback?.Notify_AlarmOrEvent(ae);
    }

    private void ReturnToNormal(string type, string msg, bool connectionUp = false, params string[] affectedDataItems) {
        AdapterAlarmOrEvent _event = AdapterAlarmOrEvent.MakeReturnToNormal(type, msg, affectedDataItems);
        _event.Connection = connectionUp;
        callback?.Notify_AlarmOrEvent(_event);
    }
}

public class ItemInfo
{
    public string ID { get; }
    public string Name { get; }
    public DataType Type { get; }
    public int Dimension { get; }
    public NodeId? Node { get; set; }

    public RelativePath RelativePath { get; } = new RelativePath();
    public NodeId StartingNode { get; } = NodeId.Null;

    public const char Separator = '/';
    private const string Objects = "Objects/";
    private const string Views = "Views/";

    public ItemInfo(string id, string name, DataType type, int dimension, string address) {
        this.ID = id;
        this.Name = name;
        this.Type = type;
        this.Dimension = dimension;

        if (string.IsNullOrEmpty(address)) {
            Node = NodeId.Null;
        }
        else if (address.StartsWith(Objects) || address.StartsWith(Views)) {
            Node = null;
            if (address.StartsWith(Objects)) {
                StartingNode = NodeId.Parse(ObjectIds.ObjectsFolder);
                string path = address.Substring(Objects.Length);
                List<string> components = GetComponents(path);
                RelativePath = new RelativePath() {
                    Elements = components.Select(comp => new RelativePathElement() { TargetName = QualifiedName.Parse(comp) }).ToArray()
                };
            }
            else {
                StartingNode = NodeId.Parse(ObjectIds.ViewsFolder);
                string path = address.Substring(Views.Length);
                List<string> components = GetComponents(path);
                RelativePath = new RelativePath() {
                    Elements = components.Select(comp => new RelativePathElement() { TargetName = QualifiedName.Parse(comp) }).ToArray()
                };
            }
        }
        else {

            try {
                Node = NodeId.Parse(address);
            }
            catch (Exception) {
                throw new Exception($"DataItem {id}: address '{address}' is not a valid OPC UA node id");
            }
        }
    }

    private static List<string> GetComponents(string path) {
        string[] componentsSource = path.Split(Separator);
        var components = new List<string>();
        foreach (string component in componentsSource) {
            if (components.Count == 0 || HasNamespaceIdx(component))
                components.Add(component);
            else
                components[components.Count - 1] = components[components.Count - 1] + Separator + component;
        }
        return components;
    }

    private static bool HasNamespaceIdx(string s) {
        int idx = s.IndexOf(':');
        if (idx <= 0) return false;
        string ns = s.Substring(0, idx);
        return int.TryParse(ns, out _);
    }
}

sealed class BrowseNode(NodeId id, QualifiedName browseName, BrowseNode? parent = null) : IEquatable<BrowseNode>
{
    public NodeId ID { get; set; } = id;
    public QualifiedName BrowseName { get; set; } = browseName;
    public BrowseNode? Parent { get; set; } = parent;

    public override string ToString() {

        if (ID.IdType == IdType.String) {
            return ID.ToString();
        }

        var sb = new StringBuilder();
        PrintPath(this, sb);
        return sb.ToString();
    }

    private static void PrintPath(BrowseNode node, StringBuilder sb) {
        if (node.Parent == null) {
            sb.Append(node.BrowseName.Name);
        }
        else {
            PrintPath(node.Parent, sb);
            sb.Append(ItemInfo.Separator);
            sb.Append(node.BrowseName.ToString());
        }
    }

    public static void BuildPath(BrowseNode node, List<BrowseNode> sb, bool includeRoot) {
        if (node.Parent == null) {
            if (includeRoot) {
                sb.Add(node);
            }
        }
        else {
            BuildPath(node.Parent, sb, includeRoot);
            sb.Add(node);
        }
    }

    public override int GetHashCode() => ID.GetHashCode();

    public bool Equals([AllowNull] BrowseNode other) => other != null && ID == other.ID;

    public override bool Equals(object? obj) {
        return obj is BrowseNode bn && Equals(bn);
    }
}
