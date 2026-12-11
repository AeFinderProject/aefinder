using System.Text.Json;
using AeFinder.Kubernetes.ResourceDefinition;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Configuration;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace AeFinder.Kubernetes.Tests;

// The production manager reads relative template paths and the namespace is static.
public abstract class KubernetesTestScope : IDisposable
{
    private readonly string _directory = Directory.GetCurrentDirectory();
    private readonly string _namespace = KubernetesConstants.AppNameSpace;

    protected KubernetesTestScope()
    {
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
        SetNamespace("credential-tests");
    }

    protected static void SetNamespace(string value) => KubernetesConstants.Initialize(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Kubernetes:AppNameSpace"] = value
        }).Build());

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_directory);
        SetNamespace(_namespace);
    }
}

public class DeploymentCredentialTests : KubernetesTestScope
{
    public static IEnumerable<object[]> DeploymentCases()
    {
        var apps = new Dictionary<string, string>
        {
            ["billing_indexer"] = "aeindexer-billing-indexer-es",
            ["blockchainapp"] = "aeindexer-blockchainapp-es",
            ["dailyholder"] = "aeindexer-dailyholder-es",
            ["genesisapp"] = "aeindexer-genesisapp-es",
            ["portkey"] = "aeindexer-portkey-es",
            ["tomorrowdao_indexer"] = "aeindexer-tomorrowdao-indexer-es",
            ["Billing_Indexer"] = "aeindexer-billing-indexer-es"
        };
        foreach (var app in apps)
        foreach (var version in new[] { "v1", "v2" })
        foreach (var type in new[] { "Full", "Query" })
        foreach (var chain in new[] { "", "AELF", "tDVV" })
            yield return new object[] { app.Key, app.Value, version, type, chain };
    }

    [Theory]
    [MemberData(nameof(DeploymentCases))]
    public void Uses_app_secret_only_on_main_container_and_preserves_resources(
        string appId, string secret, string version, string type, string chain)
    {
        SetNamespace("custom-namespace");
        var name = DeploymentHelper.GetAppDeploymentName(appId, version, type, chain);
        var label = DeploymentHelper.GetAppDeploymentLabelName(version, type, chain);
        var containerName = ContainerHelper.GetAppContainerName(appId, version, type, chain);
        var health = type == "Query" ? "/query/health" : null;
        var maxSurge = type == "Full" ? "0" : "50%";
        var maxUnavailable = type == "Full" ? "1" : "0";
        var deployment = DeploymentHelper.CreateAppDeploymentWithFileBeatSideCarDefinition(
            appId, version, type, chain, "app:test", name, label, 2, containerName, 8308,
            "app-settings", "filebeat-settings", "250m", "512Mi", "1", "1Gi", maxSurge, maxUnavailable, health);

        AssertCredentials(deployment, secret);
        Assert.Equal(name, deployment.Metadata.Name);
        Assert.DoesNotContain("_", name);
        Assert.Equal("custom-namespace", deployment.Metadata.NamespaceProperty);
        Assert.Equal(2, deployment.Spec.Replicas);
        Assert.Equal("RollingUpdate", deployment.Spec.Strategy.Type);
        Assert.Equal(maxSurge, deployment.Spec.Strategy.RollingUpdate.MaxSurge.Value);
        Assert.Equal(maxUnavailable, deployment.Spec.Strategy.RollingUpdate.MaxUnavailable.Value);
        // Numeric limits must be JSON numbers; percentage limits must remain strings.
        using var json = JsonDocument.Parse(KubernetesJson.Serialize(deployment));
        var rollingUpdate = json.RootElement.GetProperty("spec").GetProperty("strategy").GetProperty("rollingUpdate");
        if (type == "Full") Assert.Equal(0, rollingUpdate.GetProperty("maxSurge").GetInt32());
        else Assert.Equal("50%", rollingUpdate.GetProperty("maxSurge").GetString());
        Assert.Equal(type == "Full" ? 1 : 0, rollingUpdate.GetProperty("maxUnavailable").GetInt32());
        var labels = deployment.Spec.Template.Metadata.Labels;
        Assert.Equal(appId, labels[KubernetesConstants.AppIdLabelKey]);
        Assert.Equal(appId, labels[KubernetesConstants.MonitorLabelKey]);
        Assert.Equal(version, labels[KubernetesConstants.AppVersionLabelKey]);
        Assert.Equal(type, labels[KubernetesConstants.AppPodTypeLabelKey]);
        Assert.Equal(chain, labels[KubernetesConstants.AppPodChainIdLabelKey]);
        Assert.Equal(label, labels[KubernetesConstants.AppLabelKey]);
        Assert.Equal(labels, deployment.Spec.Selector.MatchLabels);
        var main = deployment.Spec.Template.Spec.Containers[0];
        Assert.Equal(containerName, main.Name);
        Assert.Equal("app:test", main.Image);
        Assert.Equal(new[] { "dotnet", "AeFinder.App.Host.dll" }, main.Command);
        Assert.Equal(8308, Assert.Single(main.Ports).ContainerPort);
        Assert.Equal("250m", main.Resources.Requests["cpu"].ToString());
        Assert.Equal("512Mi", main.Resources.Requests["memory"].ToString());
        Assert.Equal("1", main.Resources.Limits["cpu"].ToString());
        Assert.Equal("1Gi", main.Resources.Limits["memory"].ToString());
        Assert.Equal(health, main.ReadinessProbe?.HttpGet.Path);
        if (health != null)
        {
            Assert.Equal(5, main.ReadinessProbe.InitialDelaySeconds);
            Assert.Equal(5, main.ReadinessProbe.PeriodSeconds);
            Assert.Equal(1, main.ReadinessProbe.TimeoutSeconds);
            Assert.Equal(2, main.ReadinessProbe.SuccessThreshold);
            Assert.Equal(10, main.ReadinessProbe.FailureThreshold);
        }
        Assert.Collection(main.VolumeMounts,
            mount => { Assert.Equal("config-volume", mount.Name); Assert.Equal("/app/appsettings.json", mount.MountPath); Assert.Equal("appsettings.json", mount.SubPath); },
            mount => { Assert.Equal("log-volume", mount.Name); Assert.Equal("/app/Logs", mount.MountPath); },
            mount => { Assert.Equal("app-secrets-volume", mount.Name); Assert.Equal("/app/appsettings.secrets.json", mount.MountPath); Assert.True(mount.ReadOnlyProperty); Assert.Equal("appsettings.secrets.json", mount.SubPath); });
        var sidecar = deployment.Spec.Template.Spec.Containers[1];
        Assert.Equal(KubernetesConstants.FileBeatImage, sidecar.Image);
        Assert.Equal(new[] { "-c", "/etc/filebeat/filebeat.yml", "-e" }, sidecar.Args);
        Assert.Equal(2, sidecar.VolumeMounts.Count);
        Assert.Equal("filebeat.yml", sidecar.VolumeMounts[1].SubPath);
        Assert.Collection(deployment.Spec.Template.Spec.Volumes,
            volume => Assert.Equal("app-settings", volume.ConfigMap.Name),
            volume => Assert.Equal("filebeat-settings", volume.ConfigMap.Name),
            volume => Assert.NotNull(volume.EmptyDir),
            volume => Assert.Equal(secret, volume.Secret.SecretName));
        var expressions = Assert.Single(deployment.Spec.Template.Spec.Affinity.NodeAffinity
            .RequiredDuringSchedulingIgnoredDuringExecution.NodeSelectorTerms).MatchExpressions;
        Assert.Equal(new[] { "resource", "app" }, expressions.Select(e => e.Key));
        Assert.All(expressions, e => { Assert.Equal("In", e.OperatorProperty); Assert.Equal("aefinder-app", Assert.Single(e.Values)); });
    }

    internal static void AssertCredentials(V1Deployment deployment, string secret)
    {
        Assert.Equal(2, deployment.Spec.Template.Spec.Containers.Count);
        var main = deployment.Spec.Template.Spec.Containers[0];
        Assert.Null(main.Env);
        var volume = Assert.Single(deployment.Spec.Template.Spec.Volumes.Where(v => v.Secret != null));
        Assert.Equal("app-secrets-volume", volume.Name);
        Assert.Equal(secret, volume.Secret.SecretName);
        Assert.False(volume.Secret.Optional);
        var item = Assert.Single(volume.Secret.Items);
        Assert.Equal("appsettings.secrets.json", item.Key);
        Assert.Equal("appsettings.secrets.json", item.Path);
        var mount = Assert.Single(main.VolumeMounts.Where(m => m.Name == volume.Name));
        Assert.Equal("/app/appsettings.secrets.json", mount.MountPath);
        Assert.Equal("appsettings.secrets.json", mount.SubPath);
        Assert.True(mount.ReadOnlyProperty);
        Assert.Null(main.EnvFrom);
        var sidecar = deployment.Spec.Template.Spec.Containers[1];
        Assert.Equal(KubernetesConstants.FileBeatContainerName, sidecar.Name);
        Assert.Null(sidecar.Env);
        Assert.Null(sidecar.EnvFrom);
        Assert.DoesNotContain(sidecar.VolumeMounts, m => m.Name == volume.Name);

        // Assert the wire representation, including explicit false for missing-Secret/key handling.
        using var json = JsonDocument.Parse(KubernetesJson.Serialize(deployment));
        var containers = json.RootElement.GetProperty("spec").GetProperty("template")
            .GetProperty("spec").GetProperty("containers");
        Assert.False(containers[0].TryGetProperty("env", out _));
        var spec = json.RootElement.GetProperty("spec").GetProperty("template").GetProperty("spec");
        var secretVolume = Assert.Single(spec.GetProperty("volumes").EnumerateArray().Where(v => v.TryGetProperty("secret", out _)));
        Assert.False(secretVolume.GetProperty("secret").GetProperty("optional").GetBoolean());
        var secretMount = Assert.Single(containers[0].GetProperty("volumeMounts").EnumerateArray()
            .Where(m => m.GetProperty("name").GetString() == volume.Name));
        Assert.True(secretMount.GetProperty("readOnly").GetBoolean());
        Assert.False(containers[1].TryGetProperty("env", out _));
    }
}
