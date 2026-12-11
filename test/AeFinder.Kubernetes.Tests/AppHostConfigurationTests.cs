using AeFinder.App;
using AElf.EntityMapping.Elasticsearch;
using Elasticsearch.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Xunit;

namespace AeFinder.Kubernetes.Tests;

public class AppHostConfigurationTests
{
    [Theory]
    [InlineData("first-app", "first-password")]
    [InlineData("second-app", " second-password ")]
    public void Host_loads_its_own_secret_file_before_the_official_module(string username, string password)
    {
        WithHost(new { Elasticsearch = new { Username = username, Password = password } }, host =>
        {
            var client = host.Services.GetRequiredService<IElasticsearchClientProvider>().GetClient();
            Assert.Equal(username, client.ConnectionSettings.BasicAuthenticationCredentials.Username);
            Assert.Equal(password, SecureStrings.CreateString(client.ConnectionSettings.BasicAuthenticationCredentials.Password));
            Assert.Equal("https://configured-es.example:9200/", Assert.Single(client.ConnectionSettings.ConnectionPool.Nodes).Uri.AbsoluteUri);
        });
    }

    [Fact]
    public void Missing_local_file_keeps_existing_unconfigured_behavior()
    {
        WithHost(null, host => Assert.Null(host.Services.GetRequiredService<IElasticsearchClientProvider>()
            .GetClient().ConnectionSettings.BasicAuthenticationCredentials));
    }

    [Theory]
    [InlineData("{ invalid JSON")]
    [InlineData("{\"Elasticsearch\":{\"Password\":\"synthetic-private-value\"},")]
    public void Malformed_file_fails_without_exposing_its_contents(string content)
    {
        var exception = Assert.Throws<InvalidDataException>(() => WithHost(content, _ => Assert.Fail("Invalid JSON must fail")));
        Assert.DoesNotContain("synthetic-private-value", exception.ToString());
    }

    [Theory]
    [InlineData("only-user", null)]
    [InlineData(null, "synthetic-private-value")]
    [InlineData("invalid:user", "synthetic-private-value")]
    public void Incomplete_file_credentials_fail_in_the_official_provider(string username, string password)
    {
        var exception = Assert.Throws<OptionsValidationException>(() =>
            WithHost(new { Elasticsearch = new { Username = username, Password = password } },
                host => host.Services.GetRequiredService<IElasticsearchClientProvider>()));
        Assert.DoesNotContain("synthetic-private-value", exception.ToString());
    }

    [Fact]
    public void Separate_RabbitMq_file_preserves_ES_file_and_base_configuration()
    {
        var directory = Path.Combine(Path.GetTempPath(), "aefinder-combined-secrets-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(directory, "rabbitmq"));
        try
        {
            File.WriteAllText(Path.Combine(directory, "appsettings.secrets.json"),
                """{"Elasticsearch":{"Username":"es-test","Password":"es-test-password"}}""");
            File.WriteAllText(Path.Combine(directory, "rabbitmq", "appsettings.secrets.json"),
                """{"RabbitMQ":{"Connections":{"Default":{"UserName":"broker-test","Password":"broker-test-password"}}}}""");
            var configuration = new ConfigurationBuilder().SetBasePath(directory)
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["RabbitMQ:Connections:Default:HostName"] = "broker.example",
                    ["RabbitMQ:Connections:Default:Password"] = "old-value"
                }).AddAppSecretsFile().Build();
            using var disposable = (IDisposable)configuration;
            Assert.Equal("es-test", configuration["Elasticsearch:Username"]);
            Assert.Equal("es-test-password", configuration["Elasticsearch:Password"]);
            Assert.Equal("broker-test", configuration["RabbitMQ:Connections:Default:UserName"]);
            Assert.Equal("broker-test-password", configuration["RabbitMQ:Connections:Default:Password"]);
            Assert.Equal("broker.example", configuration["RabbitMQ:Connections:Default:HostName"]);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void WithHost(object secret, Action<IHost> check)
    {
        var directory = Path.Combine(Path.GetTempPath(), "aefinder-secret-host-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var variables = Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name =>
            name.Replace("__", ":").StartsWith("Elasticsearch:", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("ELASTIC_CLIENT_APIVERSIONING", StringComparison.OrdinalIgnoreCase)).ToArray();
        var previous = variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in variables) Environment.SetEnvironmentVariable(name, null);
            File.WriteAllText(Path.Combine(directory, "appsettings.json"),
                "{\"Elasticsearch\":{\"Uris\":[\"https://configured-es.example:9200\"]}}");
            if (secret != null) File.WriteAllText(Path.Combine(directory, "appsettings.secrets.json"),
                secret as string ?? System.Text.Json.JsonSerializer.Serialize(secret));
            using var host = Host.CreateDefaultBuilder(Array.Empty<string>()).UseContentRoot(directory)
                .ConfigureAppConfiguration((_, configuration) => configuration.AddAppSecretsFile())
                .ConfigureServices(services => services.AddApplication<AElfEntityMappingElasticsearchModule>())
                .Build();
            host.Services.GetRequiredService<IAbpApplicationWithExternalServiceProvider>().SetServiceProvider(host.Services);
            check(host);
        }
        finally
        {
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            Directory.Delete(directory, recursive: true);
        }
    }
}
