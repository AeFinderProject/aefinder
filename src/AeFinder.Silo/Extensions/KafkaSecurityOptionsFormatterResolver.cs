using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Streams.Kafka.Config;

namespace AeFinder.Silo.Extensions;

// The provider registers KafkaStreamOptions for Orleans startup logging. The default
// formatter includes SaslPassword, so only format the connection's non-secret fields.
internal sealed class KafkaSecurityOptionsFormatterResolver : IOptionFormatterResolver<KafkaStreamOptions>
{
    private readonly IOptionsMonitor<KafkaStreamOptions> _options;

    public KafkaSecurityOptionsFormatterResolver(IOptionsMonitor<KafkaStreamOptions> options)
    {
        _options = options;
    }

    public IOptionFormatter<KafkaStreamOptions> Resolve(string name) => new Formatter(name, _options.Get(name));

    private sealed class Formatter : IOptionFormatter<KafkaStreamOptions>
    {
        private readonly KafkaStreamOptions _options;
        public string Name { get; }

        public Formatter(string name, KafkaStreamOptions options)
        {
            Name = $"{nameof(KafkaStreamOptions)}-{name}";
            _options = options;
        }

        public IEnumerable<string> Format()
        {
            yield return $"BrokerList: {string.Join(",", _options.BrokerList ?? Array.Empty<string>())}";
            yield return $"SecurityProtocol: {_options.SecurityProtocol}";
            yield return $"SaslMechanism: {_options.SaslMechanism}";
            yield return $"SslCaLocation: {_options.SslCaLocation}";
        }
    }
}
