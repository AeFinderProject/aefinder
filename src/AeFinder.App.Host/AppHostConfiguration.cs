using Microsoft.Extensions.Configuration;

namespace AeFinder.App;

internal static class AppHostConfiguration
{
    internal static IConfigurationBuilder AddAppSecretsFile(this IConfigurationBuilder configuration)
    {
        // Deployed Pods require this file through a mandatory Secret volume. Keep local
        // hosts without a Secret compatible; mounted credentials override default providers.
        return configuration.AddJsonFile("appsettings.secrets.json", optional: true, reloadOnChange: false)
            .AddJsonFile("rabbitmq/appsettings.secrets.json", optional: true, reloadOnChange: false);
    }
}
