using AeFinder.App;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using AElf.EntityMapping.Elasticsearch;
using AeFinder.App.Deploy;
using AeFinder.Apps.Dto;
using AeFinder.Kubernetes.Adapter;
using AeFinder.Kubernetes.Manager;
using AeFinder.Options;
using Elasticsearch.Net;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Nest;
using Volo.Abp;
using Volo.Abp.EventBus.Distributed;
using Xunit;

namespace AeFinder.Kubernetes.Tests;

public class KubernetesAppManagerTests : KubernetesTestScope
{
    private const string AppId = "billing_indexer";
    private const string Version = "v1";
    private readonly Mock<IKubernetesClientAdapter> _adapter = new();
    private readonly List<V1Deployment> _deployments = new();
    private readonly List<V1ConfigMap> _configMaps = new();
    private readonly List<V1Deployment> _replaced = new();
    private readonly List<V1ConfigMap> _replacedMaps = new();
    private readonly KubernetesAppManager _manager;
    private readonly KubernetesOptions _options = new() { HostName = "https://apps.example" };

    public KubernetesAppManagerTests()
    {
        _adapter.Setup(a => a.ListConfigMapAsync(It.IsAny<string>(), default))
            .ReturnsAsync(() => new V1ConfigMapList(items: _configMaps.ToList()));
        _adapter.Setup(a => a.ListDeploymentAsync(It.IsAny<string>(), default))
            .ReturnsAsync(() => new V1DeploymentList(items: _deployments.ToList()));
        _adapter.Setup(a => a.ListServiceAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new V1ServiceList(items: new List<V1Service>()));
        _adapter.Setup(a => a.ListIngressAsync(It.IsAny<string>(), default))
            .ReturnsAsync(new V1IngressList(items: new List<V1Ingress>()));
        _adapter.Setup(a => a.ListServiceMonitorAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(JsonSerializer.SerializeToElement(new { items = Array.Empty<object>() }));
        _adapter.Setup(a => a.CreateConfigMapAsync(It.IsAny<V1ConfigMap>(), It.IsAny<string>(), default))
            .ReturnsAsync((V1ConfigMap map, string ns, CancellationToken _) =>
            {
                Assert.Equal("credential-tests", ns);
                _configMaps.Add(map);
                return map;
            });
        _adapter.Setup(a => a.CreateDeploymentAsync(It.IsAny<V1Deployment>(), It.IsAny<string>(), default))
            .ReturnsAsync((V1Deployment deployment, string ns, CancellationToken _) =>
            {
                Assert.Equal("credential-tests", ns);
                _deployments.Add(deployment);
                return deployment;
            });
        _adapter.Setup(a => a.ReadNamespacedDeploymentAsync(It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync((string name, string _, CancellationToken token) => _deployments.Single(d => d.Metadata.Name == name));
        _adapter.Setup(a => a.ReplaceNamespacedDeploymentAsync(It.IsAny<V1Deployment>(), It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync((V1Deployment deployment, string name, string ns, CancellationToken _) =>
            {
                _replaced.Add(deployment);
                return deployment;
            });
        _adapter.Setup(a => a.ReplaceNamespacedConfigMapAsync(It.IsAny<V1ConfigMap>(), It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync((V1ConfigMap map, string name, string ns, CancellationToken _) =>
            {
                _replacedMaps.Add(map);
                return map;
            });
        var limits = new Mock<IAppResourceLimitProvider>();
        limits.Setup(p => p.GetAppResourceLimitAsync(It.IsAny<string>())).ReturnsAsync(new AppResourceLimitDto
        {
            AppFullPodRequestCpuCore = "500m", AppFullPodRequestMemory = "1Gi",
            AppFullPodLimitCpuCore = "1", AppFullPodLimitMemory = "2Gi",
            AppQueryPodRequestCpuCore = "250m", AppQueryPodRequestMemory = "512Mi", AppPodReplicas = 3,
            MaxEntityCallCount = 11, MaxEntitySize = 12, MaxLogCallCount = 13, MaxLogSize = 14, MaxContractCallCount = 15
        });
        var options = new Mock<IOptionsSnapshot<KubernetesOptions>>();
        options.SetupGet(o => o.Value).Returns(_options);
        _manager = new KubernetesAppManager(NullLogger<KubernetesAppManager>.Instance, _adapter.Object,
            limits.Object, new Mock<IDistributedEventBus>().Object, options.Object);
    }

    private void ConfigureRabbitMq(string name)
    {
        _options.AppHostRabbitMqSecretName = name;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RabbitMq_file_is_mandatory_readonly_and_only_mounted_in_Full(bool multiple)
    {
        ConfigureRabbitMq("apphost-broker-test");
        foreach (var version in new[] { "v1", "v2" })
            await _manager.CreateNewAppAsync(AppId, version, "app:test", Chains(multiple));
        foreach (var deployment in _deployments)
        {
            var esOnly = k8s.KubernetesJson.Deserialize<V1Deployment>(k8s.KubernetesJson.Serialize(deployment));
            esOnly.Spec.Template.Spec.Volumes = esOnly.Spec.Template.Spec.Volumes
                .Where(v => v.Name != "rabbitmq-secret-volume").ToList();
            DeploymentCredentialTests.AssertCredentials(esOnly, "aeindexer-billing-indexer-es");
            var pod = deployment.Spec.Template.Spec;
            bool full = deployment.Spec.Template.Metadata.Labels[KubernetesConstants.AppPodTypeLabelKey] == "Full";
            Assert.DoesNotContain(pod.Containers.SelectMany(c => c.Env ?? new List<V1EnvVar>()),
                e => e.Name.StartsWith("RabbitMQ__"));
            var volume = pod.Volumes.SingleOrDefault(v => v.Name == "rabbitmq-secret-volume");
            if (!full)
            {
                Assert.Null(volume);
                continue;
            }
            Assert.NotNull(volume);
            Assert.Equal("apphost-broker-test", volume.Secret.SecretName);
            Assert.False(volume.Secret.Optional);
            var item = Assert.Single(volume.Secret.Items);
            Assert.Equal("appsettings.secrets.json", item.Key);
            Assert.Equal("appsettings.secrets.json", item.Path);
            var mount = Assert.Single(pod.Containers[0].VolumeMounts.Where(m => m.Name == volume.Name));
            Assert.Equal("/app/rabbitmq/appsettings.secrets.json", mount.MountPath);
            Assert.Equal("appsettings.secrets.json", mount.SubPath);
            Assert.True(mount.ReadOnlyProperty);
            Assert.DoesNotContain(pod.Containers[1].VolumeMounts, m => m.Name == volume.Name);
            using var json = JsonDocument.Parse(k8s.KubernetesJson.Serialize(deployment));
            var wireVolume = json.RootElement.GetProperty("spec").GetProperty("template").GetProperty("spec")
                .GetProperty("volumes").EnumerateArray().Single(v => v.GetProperty("name").GetString() == volume.Name);
            Assert.False(wireVolume.GetProperty("secret").GetProperty("optional").GetBoolean());
        }
        Assert.DoesNotContain(_configMaps, map => map.Data.Values.Any(v => v.Contains("apphost-broker-test")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task RabbitMq_unconfigured_name_preserves_legacy_generation(string name)
    {
        ConfigureRabbitMq(name);
        await _manager.CreateNewAppAsync(AppId, Version, "app:test", Chains(false));
        Assert.All(_deployments, d =>
        {
            DeploymentCredentialTests.AssertCredentials(d, "aeindexer-billing-indexer-es");
            Assert.DoesNotContain(d.Spec.Template.Spec.Volumes, v => v.Name == "rabbitmq-secret-volume");
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RabbitMq_updates_preserve_mounts_and_destroy_redeploy_changes_reference(bool updateConfig)
    {
        ConfigureRabbitMq("original-broker");
        await _manager.CreateNewAppAsync(AppId, Version, "old:image", Chains(true));
        ConfigureRabbitMq("changed-broker");
        await _manager.RestartAppAsync(AppId, Version, Chains(true));
        await _manager.UpdateAppDockerImageAsync(AppId, Version, "new:image", Chains(true), updateConfig);
        await _manager.CreateNewAppAsync(AppId, Version, "new:image", Chains(true));
        Assert.Equal(3, _deployments.Count);
        Assert.All(_deployments.Where(d => d.Spec.Template.Metadata.Labels[KubernetesConstants.AppPodTypeLabelKey] == "Full"),
            d => Assert.Equal("original-broker", Assert.Single(d.Spec.Template.Spec.Volumes.Where(v => v.Name == "rabbitmq-secret-volume")).Secret.SecretName));
        _adapter.Setup(a => a.DeleteDeploymentAsync(It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync((string name, string ns, CancellationToken _) =>
            {
                _deployments.RemoveAll(d => d.Metadata.Name == name);
                return new V1Status();
            });
        _adapter.Setup(a => a.DeleteConfigMapAsync(It.IsAny<string>(), It.IsAny<string>(), default))
            .ReturnsAsync((string name, string ns, CancellationToken _) =>
            {
                _configMaps.RemoveAll(m => m.Metadata.Name == name);
                return new V1Status();
            });
        await _manager.DestroyAppAsync(AppId, Version, Chains(true));
        Assert.Empty(_deployments);
        await _manager.CreateNewAppAsync(AppId, Version, "new:image", Chains(true));
        Assert.All(_deployments.Where(d => d.Spec.Template.Metadata.Labels[KubernetesConstants.AppPodTypeLabelKey] == "Full"),
            d => Assert.Equal("changed-broker", Assert.Single(d.Spec.Template.Spec.Volumes.Where(v => v.Name == "rabbitmq-secret-volume")).Secret.SecretName));
    }

    [Fact]
    public void RabbitMq_json_file_overrides_credentials_without_replacing_other_settings()
    {
        var directory = Path.Combine(Path.GetTempPath(), "aefinder-secret-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "appsettings.secrets.json"),
                """{"RabbitMQ":{"Connections":{"Default":{"UserName":"test-user","Password":"test-only"}}}}""");
            var configuration = new ConfigurationBuilder()
                .SetBasePath(directory)
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["RabbitMQ:Connections:Default:HostName"] = "broker.example",
                    ["RabbitMQ:Connections:Default:Password"] = "old-test-value",
                    ["AppInfo:AppId"] = AppId
                })
                .AddJsonFile("appsettings.secrets.json", optional: true, reloadOnChange: false).Build();
            using var disposable = (IDisposable)configuration;
            Assert.Equal("test-only", configuration["RabbitMQ:Connections:Default:Password"]);
            Assert.Equal("test-user", configuration["RabbitMQ:Connections:Default:UserName"]);
            Assert.Equal("broker.example", configuration["RabbitMQ:Connections:Default:HostName"]);
            Assert.Equal(AppId, configuration["AppInfo:AppId"]);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static List<string> Chains(bool multiple) => multiple ? new() { "AELF", "tDVV" } : new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateNewApp_generates_real_templates_and_shared_credentials_for_all_versions(bool multiple)
    {
        foreach (var version in new[] { "v1", "v2" })
        {
            var url = await _manager.CreateNewAppAsync(AppId, version, "app:test", Chains(multiple));
            Assert.Equal($"https://apps.example/{AppId}/{version}/graphql", url);
        }
        Assert.Equal(multiple ? 6 : 4, _deployments.Count);
        foreach (var deployment in _deployments)
        {
            DeploymentCredentialTests.AssertCredentials(deployment, "aeindexer-billing-indexer-es");
            var labels = deployment.Spec.Template.Metadata.Labels;
            Assert.Equal(AppId, labels[KubernetesConstants.AppIdLabelKey]);
            var main = deployment.Spec.Template.Spec.Containers[0];
            bool full = labels[KubernetesConstants.AppPodTypeLabelKey] == "Full";
            Assert.Equal(full ? 1 : 3, deployment.Spec.Replicas);
            Assert.Equal(full ? "500m" : "250m", main.Resources.Requests["cpu"].ToString());
            if (full) { Assert.Null(main.ReadinessProbe); Assert.NotNull(main.Resources.Limits); }
            else { Assert.NotNull(main.ReadinessProbe); Assert.Null(main.Resources.Limits); }
        }
        var appMaps = _configMaps.Where(m => m.Data.ContainsKey("appsettings.json")).ToList();
        Assert.Equal(_deployments.Count, appMaps.Count);
        Assert.All(appMaps, AssertAppConfig);
        // ConfigMaps contain settings and Filebeat config only; ES credentials are Secret refs.
        Assert.DoesNotContain(_configMaps, m => m.Data.Values.Any(v => v.Contains("Elasticsearch__Password")));
    }

    private static void AssertAppConfig(V1ConfigMap map)
    {
        using var document = JsonDocument.Parse(map.Data["appsettings.json"]);
        using var template = JsonDocument.Parse(File.ReadAllText(KubernetesConstants.AppSettingTemplateFilePath));
        var config = document.RootElement;
        Assert.Equal(AppId, config.GetProperty("AppInfo").GetProperty("AppId").GetString());
        var es = config.GetProperty("Elasticsearch");
        Assert.Equal("", es.GetProperty("CertificateFingerprint").GetString());
        Assert.False(es.GetProperty("EnableApiVersioningHeader").GetBoolean());
        Assert.False(es.TryGetProperty("Username", out _));
        Assert.False(es.TryGetProperty("Password", out _));
        foreach (var key in new[] { "Uris", "NumberOfShards", "NumberOfReplicas" })
            Assert.Equal(template.RootElement.GetProperty("Elasticsearch").GetProperty(key).GetRawText(), es.GetProperty(key).GetRawText());
        Assert.Equal("11", config.GetProperty("OperationLimit").GetProperty("MaxEntityCallCount").GetString());
        Assert.Equal("15", config.GetProperty("OperationLimit").GetProperty("MaxContractCallCount").GetString());
    }

    [Theory]
    [InlineData("Full")]
    [InlineData("Query")]
    public async Task Generated_secret_file_is_consumed_by_the_official_client(string clientType)
    {
        await ConsumeGeneratedConfig(clientType, (client, config) =>
        {
            Assert.Equal(AppId, config["AppInfo:AppId"]);
            Assert.Equal(clientType, config["AppInfo:ClientType"]);
            Assert.Equal("", config["Elasticsearch:CertificateFingerprint"]);
            Assert.False(bool.Parse(config["Elasticsearch:EnableApiVersioningHeader"]));
            Assert.NotNull(client.ConnectionSettings.BasicAuthenticationCredentials);
            Assert.Equal("synthetic-user", client.ConnectionSettings.BasicAuthenticationCredentials.Username);
            Assert.Equal(SyntheticPassword, SecureStrings.CreateString(client.ConnectionSettings.BasicAuthenticationCredentials.Password));
            Assert.Null(client.ConnectionSettings.CertificateFingerprint);
            Assert.False(client.ConnectionSettings.EnableApiVersioningHeader);
        }, new() { ["username"] = "synthetic-user", ["password"] = SyntheticPassword });
    }

    [Theory]
    [InlineData("Full", false)]
    [InlineData("Query", false)]
    [InlineData("Full", true)]
    [InlineData("Query", true)]
    public async Task Generated_https_endpoints_replace_the_official_default_node(string clientType, bool environmentOverride)
    {
        var expected = environmentOverride
            ? new[] { "https://environment-es.example:9200", "https://second-es.example:9200" }
            : new[] { "https://configured-es.example:9200" };
        await ConsumeGeneratedConfig(clientType, (client, _) =>
        {
            Assert.Equal(expected.OrderBy(uri => uri), client.ConnectionSettings.ConnectionPool.Nodes
                .Select(node => node.Uri.GetLeftPart(UriPartial.Authority)).OrderBy(uri => uri));
        }, editJson: json => json["Elasticsearch"]["Uris"] = new JsonArray("https://configured-es.example:9200"),
            environment: environmentOverride ? new()
            {
                ["Elasticsearch__Uris__0"] = expected[0],
                ["Elasticsearch__Uris__1"] = expected[1]
            } : null);
    }

    private const string SyntheticPassword = "synthetic-only-secret";

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("", "", false)]
    [InlineData("synthetic-user", SyntheticPassword, true)]
    [InlineData("synthetic-user", " ", true)]
    [InlineData("synthetic-user", "synthetic:password", true)]
    public async Task Official_client_preserves_unset_empty_and_valid_password_behavior(
        string username, string password, bool authenticated)
    {
        // This covers optional local file compatibility; deployed Pods still require the Secret key.
        await ConsumeGeneratedConfig("Full", (client, config) =>
        {
            Assert.Equal(username, config["Elasticsearch:Username"]);
            Assert.Equal(password, config["Elasticsearch:Password"]);
            var credentials = client.ConnectionSettings.BasicAuthenticationCredentials;
            if (!authenticated) Assert.Null(credentials);
            else
            {
                Assert.NotNull(credentials);
                Assert.Equal(username, credentials.Username);
                Assert.Equal(password, SecureStrings.CreateString(credentials.Password));
            }
        }, editJson: json =>
        {
            if (username != null) json["Elasticsearch"]["Username"] = username;
            if (password != null) json["Elasticsearch"]["Password"] = password;
        });
    }

    [Theory]
    [InlineData("synthetic-user", null)]
    [InlineData(null, SyntheticPassword)]
    [InlineData("synthetic-user", "")]
    [InlineData("", SyntheticPassword)]
    [InlineData(" ", SyntheticPassword)]
    [InlineData("\t", SyntheticPassword)]
    [InlineData("synthetic:user", SyntheticPassword)]
    [InlineData("synthetic\nuser", SyntheticPassword)]
    public async Task Official_client_rejects_partial_or_invalid_username_without_exposing_password(
        string username, string password)
    {
        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => ConsumeGeneratedConfig("Query",
            (_, _) => Assert.Fail("Invalid credentials must be rejected before returning a client"),
            editJson: json =>
            {
                if (username != null) json["Elasticsearch"]["Username"] = username;
                if (password != null) json["Elasticsearch"]["Password"] = password;
            }));
        Assert.DoesNotContain(SyntheticPassword, error.ToString());
    }

    [Theory]
    [InlineData("Full")]
    [InlineData("Query")]
    public async Task Secret_file_credentials_override_json_and_legacy_environment(string clientType)
    {
        var fingerprint = new string('A', 64);
        await ConsumeGeneratedConfig(clientType, (client, config) =>
        {
            Assert.Equal("synthetic-user", client.ConnectionSettings.BasicAuthenticationCredentials.Username);
            Assert.Equal(SyntheticPassword, SecureStrings.CreateString(client.ConnectionSettings.BasicAuthenticationCredentials.Password));
            Assert.Equal(fingerprint, client.ConnectionSettings.CertificateFingerprint);
            Assert.False(client.ConnectionSettings.EnableApiVersioningHeader);
            Assert.Equal(fingerprint, config["Elasticsearch:CertificateFingerprint"]);
        }, new() { ["username"] = "synthetic-user", ["password"] = SyntheticPassword }, json =>
        {
            json["Elasticsearch"]["Username"] = "json-user";
            json["Elasticsearch"]["Password"] = "json-password";
            json["Elasticsearch"]["CertificateFingerprint"] = new string('B', 64);
            json["Elasticsearch"]["EnableApiVersioningHeader"] = true;
        }, new()
        {
            ["Elasticsearch__CertificateFingerprint"] = fingerprint,
            ["Elasticsearch__EnableApiVersioningHeader"] = "false",
            ["Elasticsearch__Username"] = "legacy-user",
            ["Elasticsearch__Password"] = "legacy-password"
        });
    }

    [Theory]
    [InlineData("", false, null)]
    [InlineData("", true, null)]
    [InlineData(" ", false, null)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true,
        "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("not-a-sha256", true, "not-a-sha256")]
    public async Task Official_client_consumes_fingerprint_and_header_settings_without_proving_TLS(
        string fingerprint, bool header, string expectedFingerprint)
    {
        await ConsumeGeneratedConfig("Query", (client, _) =>
        {
            Assert.Equal(expectedFingerprint, client.ConnectionSettings.CertificateFingerprint);
            Assert.Equal(header, client.ConnectionSettings.EnableApiVersioningHeader);
        }, editJson: json =>
        {
            json["Elasticsearch"]["CertificateFingerprint"] = fingerprint;
            json["Elasticsearch"]["EnableApiVersioningHeader"] = header;
        });
    }

    [Theory]
    [InlineData(false, false, typeof(UriFormatException))]
    [InlineData(true, false, typeof(OptionsValidationException))]
    [InlineData(true, true, typeof(InvalidOperationException))]
    public async Task Official_client_validation_order_is_binding_then_credentials_then_URI(
        bool partialCredentials, bool invalidBoolean, Type expectedError)
    {
        var error = await Record.ExceptionAsync(() => ConsumeGeneratedConfig("Full",
            (_, _) => Assert.Fail("Invalid configuration must be rejected before returning a client"),
            editJson: json =>
            {
                json["Elasticsearch"]["Uris"] = new JsonArray("not a URI");
                if (partialCredentials) json["Elasticsearch"]["Password"] = SyntheticPassword;
                if (invalidBoolean) json["Elasticsearch"]["EnableApiVersioningHeader"] = "invalid-bool";
            }));
        Assert.NotNull(error);
        Assert.Equal(expectedError, error.GetType());
        Assert.DoesNotContain(SyntheticPassword, error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consumer_fixture_isolates_and_restores_environment_on_success_and_rejection(bool reject)
    {
        var seeded = new Dictionary<string, string>
        {
            ["elasticsearch:Username"] = "inherited-user",
            ["Elasticsearch__Uris__7"] = "not a URI",
            ["ELASTIC_CLIENT_APIVERSIONING"] = "true"
        };
        var previous = seeded.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var pair in seeded) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            var consume = () => ConsumeGeneratedConfig("Query", (client, _) =>
            {
                Assert.Null(client.ConnectionSettings.BasicAuthenticationCredentials);
                Assert.False(client.ConnectionSettings.EnableApiVersioningHeader);
            }, secret: reject ? new() { ["password"] = SyntheticPassword } : null);
            if (reject) await Assert.ThrowsAsync<OptionsValidationException>(consume);
            else await consume();
            foreach (var pair in seeded) Assert.Equal(pair.Value, Environment.GetEnvironmentVariable(pair.Key));
        }
        finally
        {
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    // This is the real module/provider boundary, not Host startup or a kubelet/ES test.
    private async Task ConsumeGeneratedConfig(string clientType, Action<IElasticClient, IConfiguration> assertClient,
        Dictionary<string, string> secret = null, Action<JsonObject> editJson = null,
        Dictionary<string, string> environment = null)
    {
        await _manager.CreateNewAppAsync(AppId, Version, "app:test", Chains(false));
        var deployment = Assert.Single(_deployments.Where(d =>
            d.Spec.Template.Metadata.Labels[KubernetesConstants.AppPodTypeLabelKey] == clientType));
        DeploymentCredentialTests.AssertCredentials(deployment, "aeindexer-billing-indexer-es");
        var volume = Assert.Single(deployment.Spec.Template.Spec.Volumes.Where(v => v.Name == "config-volume"));
        var map = Assert.Single(_configMaps.Where(m => m.Metadata.Name == volume.ConfigMap.Name));
        AssertAppConfig(map);
        var json = JsonNode.Parse(map.Data["appsettings.json"]).AsObject();
        editJson?.Invoke(json);

        // Clear only relevant inherited variables, including ':' aliases and indexed URI entries.
        // AddEnvironmentVariables is case insensitive and normalizes '__' to ':'.
        var variables = Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name =>
            name.Replace("__", ":").StartsWith("Elasticsearch:", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("ELASTIC_CLIENT_APIVERSIONING", StringComparison.OrdinalIgnoreCase))
            .Concat(environment?.Keys ?? Enumerable.Empty<string>()).Distinct().ToArray();
        var previous = variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var directory = Path.Combine(Path.GetTempPath(), "aefinder-file-consumer-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var name in variables) Environment.SetEnvironmentVariable(name, null);
            if (environment != null)
                foreach (var pair in environment) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            File.WriteAllText(Path.Combine(directory, "appsettings.json"), json.ToJsonString());
            if (secret != null)
            {
                var credentials = new JsonObject();
                if (secret.TryGetValue("username", out var username)) credentials["Username"] = username;
                if (secret.TryGetValue("password", out var password)) credentials["Password"] = password;
                File.WriteAllText(Path.Combine(directory, "appsettings.secrets.json"),
                    new JsonObject { ["Elasticsearch"] = credentials }.ToJsonString());
            }
            using var configuration = (ConfigurationRoot)new ConfigurationBuilder().SetBasePath(directory)
                .AddJsonFile("appsettings.json").AddEnvironmentVariables().AddAppSecretsFile().Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            using var app = services.AddApplication<AElfEntityMappingElasticsearchModule>();
            using var provider = services.BuildServiceProvider();
            app.SetServiceProvider(provider);
            var consumer = provider.GetRequiredService<IElasticsearchClientProvider>();
            Assert.IsType<ElasticsearchClientProvider>(consumer);
            assertClient(consumer.GetClient(), configuration);
        }
        finally
        {
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CreateNewApp_skips_existing_deployments_and_configmaps_including_legacy_resources()
    {
        await _manager.CreateNewAppAsync(AppId, Version, "old:image", Chains(true));
        foreach (var deployment in _deployments)
        {
            deployment.Spec.Template.Spec.Containers[0].VolumeMounts.RemoveAll(m => m.Name == "app-secrets-volume");
            deployment.Spec.Template.Spec.Volumes.RemoveAll(v => v.Name == "app-secrets-volume");
        }
        var maps = _configMaps.ToArray();
        await _manager.CreateNewAppAsync(AppId, Version, "new:image", Chains(true));
        Assert.Equal(3, _deployments.Count);
        Assert.Equal(6, _configMaps.Count);
        Assert.Equal(maps, _configMaps);
        Assert.All(_deployments, d =>
        {
            Assert.DoesNotContain(d.Spec.Template.Spec.Volumes, v => v.Secret != null);
            Assert.DoesNotContain(d.Spec.Template.Spec.Containers[0].VolumeMounts, m => m.Name == "app-secrets-volume");
            Assert.Equal("old:image", d.Spec.Template.Spec.Containers[0].Image);
        });
        Assert.Empty(_replaced);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Restart_and_update_image_preserve_environment_and_secret_mounts_without_retrofitting_legacy(bool multiple, bool legacy)
    {
        await _manager.CreateNewAppAsync(AppId, Version, "old:image", Chains(multiple));
        foreach (var d in _deployments)
        {
            if (legacy)
            {
                d.Spec.Template.Spec.Containers[0].VolumeMounts.RemoveAll(m => m.Name == "app-secrets-volume");
                d.Spec.Template.Spec.Volumes.RemoveAll(v => v.Name == "app-secrets-volume");
            }
            d.Spec.Template.Spec.Containers[0].Env = new List<V1EnvVar> { new("EXISTING_SETTING", value: "preserved") };
        }
        // Snapshot credential mounts and volumes as well as pre-existing unrelated environment.
        string Snapshot(V1Deployment d) => JsonSerializer.Serialize(new
        {
            d.Spec.Template.Spec.Containers[0].Env,
            d.Spec.Template.Spec.Containers[0].VolumeMounts,
            d.Spec.Template.Spec.Volumes
        });
        var snapshots = _deployments.ToDictionary(d => d.Metadata.Name, Snapshot);
        void AssertPreservedEnvironments()
        {
            Assert.All(_replaced, d =>
            {
                Assert.Equal(snapshots[d.Metadata.Name], Snapshot(d));
                var env = Assert.Single(d.Spec.Template.Spec.Containers[0].Env);
                Assert.Equal("EXISTING_SETTING", env.Name);
                Assert.Equal("preserved", env.Value);
                Assert.Null(env.ValueFrom);
                if (legacy) Assert.DoesNotContain(d.Spec.Template.Spec.Volumes, v => v.Secret != null);
                else
                {
                    var volume = Assert.Single(d.Spec.Template.Spec.Volumes.Where(v => v.Secret != null));
                    Assert.Equal("aeindexer-billing-indexer-es", volume.Secret.SecretName);
                    Assert.False(volume.Secret.Optional);
                    Assert.True(Assert.Single(d.Spec.Template.Spec.Containers[0].VolumeMounts
                        .Where(m => m.Name == volume.Name)).ReadOnlyProperty);
                }
            });
        }

        await _manager.RestartAppAsync(AppId, Version, Chains(multiple));
        Assert.Equal(_deployments.Count, _replaced.Count);
        AssertPreservedEnvironments();
        Assert.All(_replaced, d => Assert.Equal("old:image", d.Spec.Template.Spec.Containers[0].Image));
        _replaced.Clear();
        await _manager.UpdateAppDockerImageAsync(AppId, Version, "new:image", Chains(multiple), true);
        Assert.Equal(_deployments.Count, _replaced.Count);
        AssertPreservedEnvironments();
        Assert.Equal(_deployments.Count, _replacedMaps.Count);
        Assert.All(_replacedMaps, AssertAppConfig);
        for (var i = 0; i < _deployments.Count; i++)
        {
            var d = _deployments[i];
            Assert.Equal("new:image", d.Spec.Template.Spec.Containers[0].Image);
            Assert.True(d.Spec.Template.Metadata.Annotations.ContainsKey("kubectl.kubernetes.io/restartedAt"));
            Assert.Equal(KubernetesConstants.FileBeatImage, d.Spec.Template.Spec.Containers[1].Image);
        }
    }

    [Fact]
    public async Task Missing_deployments_and_configmaps_are_not_created_by_restart_or_update()
    {
        await _manager.RestartAppAsync(AppId, Version, Chains(true));
        await _manager.UpdateAppDockerImageAsync(AppId, Version, "new:image", Chains(true), true);
        Assert.Empty(_deployments);
        Assert.Empty(_configMaps);
        Assert.Empty(_replaced);
        Assert.Empty(_replacedMaps);
    }

    [Fact]
    public async Task Missing_main_container_skips_image_replace_and_missing_configmap_skips_config_replace()
    {
        await _manager.CreateNewAppAsync(AppId, Version, "old:image", Chains(false));
        foreach (var d in _deployments) d.Spec.Template.Spec.Containers.RemoveAt(0);
        _configMaps.Clear();
        await _manager.UpdateAppDockerImageAsync(AppId, Version, "new:image", Chains(false), true);
        Assert.Empty(_replaced);
        Assert.Empty(_replacedMaps);
        Assert.All(_deployments, d => Assert.Equal(KubernetesConstants.FileBeatImage, Assert.Single(d.Spec.Template.Spec.Containers).Image));
    }

    [Fact]
    public async Task Adapter_create_failure_propagates_without_claiming_success_or_creating_query()
    {
        var failure = new InvalidOperationException("adapter unavailable");
        _adapter.Setup(a => a.CreateDeploymentAsync(It.IsAny<V1Deployment>(), It.IsAny<string>(), default))
            .ThrowsAsync(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _manager.CreateNewAppAsync(AppId, Version, "app:test", Chains(false))));
        Assert.Empty(_deployments);
        Assert.Equal(2, _configMaps.Count); // Existing partial-create behavior is preserved.
    }
}
