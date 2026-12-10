using System;
using Microsoft.Extensions.Configuration;
using Orleans.Streams.Kafka.Config;

namespace AeFinder.Silo.Extensions;

internal static class KafkaSecurityConfiguration
{
    public static void Configure(KafkaStreamOptions options, IConfiguration configuration)
    {
        var protocolValue = configuration["Kafka:SecurityProtocol"] ?? nameof(SecurityProtocol.Plaintext);
        if (!Enum.TryParse<SecurityProtocol>(protocolValue, true, out var protocol) || !Enum.IsDefined(protocol))
        {
            throw new InvalidOperationException("Kafka:SecurityProtocol must be Plaintext, Ssl, SaslPlaintext or SaslSsl.");
        }

        options.SecurityProtocol = protocol;
        if (protocol is SecurityProtocol.Ssl or SecurityProtocol.SaslSsl)
        {
            // A missing CA path uses librdkafka's system trust store.
            var caLocation = configuration["Kafka:SslCaLocation"];
            options.SslCaLocation = string.IsNullOrWhiteSpace(caLocation) ? null : caLocation;
        }

        if (protocol is not (SecurityProtocol.SaslPlaintext or SecurityProtocol.SaslSsl))
        {
            return;
        }

        var mechanismValue = configuration["Kafka:SaslMechanism"] ?? nameof(SaslMechanism.Plain);
        if (!Enum.TryParse<SaslMechanism>(mechanismValue, true, out var mechanism) ||
            mechanism is not (SaslMechanism.Plain or SaslMechanism.ScramSha256 or SaslMechanism.ScramSha512))
        {
            throw new InvalidOperationException("Kafka:SaslMechanism must be Plain, ScramSha256 or ScramSha512 for username/password authentication.");
        }

        var username = configuration["Kafka:Username"];
        var password = configuration["Kafka:Password"];
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            throw new InvalidOperationException("Kafka:Username and Kafka:Password are required for SASL authentication.");
        }

        options.SaslMechanism = mechanism;
        options.SaslUserName = username;
        options.SaslPassword = password;
    }
}
