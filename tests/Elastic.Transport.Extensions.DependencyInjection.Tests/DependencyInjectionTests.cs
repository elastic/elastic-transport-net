// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elastic.Transport.Extensions.DependencyInjection.Tests;

public class DependencyInjectionTests
{
	private static IConfiguration Section(params (string Key, string Value)[] values) =>
		new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => $"Elastic:{v.Key}", v => (string?)v.Value)).Build().GetSection("Elastic");

	private static ServiceProvider Provider(Action<IServiceCollection> register)
	{
		var services = new ServiceCollection();
		register(services);
		return services.BuildServiceProvider();
	}

	[Test]
	public void SettingsAreReadFromConfiguration()
	{
		using var provider = Provider(s => s.AddElasticTransport(Section(
			("Nodes:0", "http://a:9200"), ("Nodes:1", "http://b:9200"),
			("RequestTimeout", "00:00:07"), ("PingTimeout", "00:00:02"), ("DeadTimeout", "00:03:00"),
			("MaximumRetries", "4"), ("DisableAuditTrail", "true"), ("EnableHttpCompression", "false"))));

		var config = provider.GetRequiredService<ITransportConfiguration>();

		_ = config.NodePool.Should().BeOfType<StaticNodePool>();
		_ = config.NodePool.Nodes.Select(n => n.Uri.Host).Should().BeEquivalentTo(["a", "b"]);
		_ = config.RequestTimeout.Should().Be(TimeSpan.FromSeconds(7));
		_ = config.PingTimeout.Should().Be(TimeSpan.FromSeconds(2));
		_ = config.DeadTimeout.Should().Be(TimeSpan.FromMinutes(3));
		_ = config.MaxRetries.Should().Be(4);
		_ = config.DisableAuditTrail.Should().BeTrue();
		_ = config.EnableHttpCompression.Should().BeFalse();
	}

	[Test]
	public void TheNodePoolFollowsTheSettings()
	{
		NodePool PoolOf(params (string, string)[] values)
		{
			using var provider = Provider(s => s.AddElasticTransport(Section(values)));
			return provider.GetRequiredService<ITransportConfiguration>().NodePool;
		}

		_ = PoolOf(("Uri", "http://a:9200")).Should().BeOfType<SingleNodePool>();
		_ = PoolOf(("Nodes:0", "http://a:9200"), ("Sniffing", "true")).Should().BeOfType<SniffingNodePool>();
		_ = PoolOf(("CloudId", "name:ZXVyb3BlLXdlc3QxLmdjcC5jbG91ZC5lcy5pbzo0NDMkYWJjJGRlZg=="), ("ApiKey", "key")).Should().BeOfType<CloudNodePool>();
	}

	[Test]
	public void AnApiKeyBecomesTheAuthorizationHeader()
	{
		using var provider = Provider(s => s.AddElasticTransport(Section(("Uri", "http://a:9200"), ("ApiKey", "abc"))));

		_ = provider.GetRequiredService<ITransportConfiguration>().Authentication.Should().BeOfType<ApiKey>();
	}

	[Test]
	public void AKeyTheTransportDoesNotKnowIsAnError()
	{
		using var provider = Provider(s => s.AddElasticTransport(Section(("Uri", "http://a:9200"), ("RequestTimout", "00:00:07"))));

		var failure = () => provider.GetRequiredService<ITransportConfiguration>();

		_ = failure.Should().Throw<InvalidOperationException>().WithMessage("*'Elastic'*RequestTimout*");
	}

	[Test]
	public void AmbiguousOrMissingNodesAreAnError()
	{
		Func<ITransportConfiguration> Resolve(params (string, string)[] values)
		{
			var provider = Provider(s => s.AddElasticTransport(Section(values)));
			return () => provider.GetRequiredService<ITransportConfiguration>();
		}

		_ = Resolve(("Nodes:0", "http://a:9200"), ("Uri", "http://b:9200")).Should().Throw<InvalidOperationException>().WithMessage("*exactly one of*");
		_ = Resolve(("RequestTimeout", "00:00:07")).Should().Throw<InvalidOperationException>().WithMessage("*exactly one of*");
	}

	[Test]
	public void ConflictingOrIncompleteCredentialsAreAnError()
	{
		Func<ITransportConfiguration> Resolve(params (string, string)[] values)
		{
			var provider = Provider(s => s.AddElasticTransport(Section(values)));
			return () => provider.GetRequiredService<ITransportConfiguration>();
		}

		_ = Resolve(("Uri", "http://a:9200"), ("ApiKey", "k"), ("Username", "u"), ("Password", "p")).Should().Throw<InvalidOperationException>().WithMessage("*Set one*");
		_ = Resolve(("Uri", "http://a:9200"), ("Username", "u")).Should().Throw<InvalidOperationException>().WithMessage("*Set both*");
		_ = Resolve(("CloudId", "name:ZXVyb3BlLXdlc3QxLmdjcC5jbG91ZC5lcy5pbzo0NDMkYWJjJGRlZg==")).Should().Throw<InvalidOperationException>().WithMessage("*needs an ApiKey*");
	}

	[Test]
	[Arguments("RequestTimeout", "soon")]
	[Arguments("MaximumRetries", "many")]
	[Arguments("DisablePing", "maybe")]
	[Arguments("Uri", "not a uri")]
	public void AValueThatDoesNotParseNamesTheKey(string key, string value)
	{
		var settings = key == "Uri" ? new[] { (key, value) } : new[] { ("Uri", "http://a:9200"), (key, value) };
		using var provider = Provider(s => s.AddElasticTransport(Section(settings)));

		var failure = () => provider.GetRequiredService<ITransportConfiguration>();

		_ = failure.Should().Throw<InvalidOperationException>().WithMessage($"*'{value}'*");
	}

	[Test]
	public async Task SettingsFromAFileCanBeCombinedWithAnInvokerOfYourOwn()
	{
		var invoker = new InMemoryRequestInvoker("{\"from\":\"invoker\"}"u8.ToArray());
		using var provider = Provider(s => s.AddElasticTransport(_ => Section(("Uri", "http://a:9200"), ("RequestTimeout", "00:00:07")).ToTransportConfiguration(invoker)));

		var transport = provider.GetRequiredService<ITransport>();
		var response = await transport.GetAsync<StringResponse>("/");

		_ = response.Body.Should().Contain("invoker");
		_ = transport.Configuration.RequestTimeout.Should().Be(TimeSpan.FromSeconds(7));
	}

	[Test]
	public void AdditionalKeysAreAcceptedWithoutCaseAndOthersStillFail()
	{
		var section = Section(("Uri", "http://a:9200"), ("RequestTimeout", "00:00:07"), ("nodetype", "x"), ("ExtraSetting", "1"));

		var descriptor = section.ToTransportConfiguration(["NodeType", "ExtraSetting"]);

		_ = ((ITransportConfiguration)descriptor).RequestTimeout.Should().Be(TimeSpan.FromSeconds(7));

		var misspelled = Section(("Uri", "http://a:9200"), ("RequestTimout", "00:00:07"), ("NodeType", "x"));
		var misspelledRead = () => misspelled.ToTransportConfiguration(["NodeType"]);
		_ = misspelledRead.Should().Throw<InvalidOperationException>().WithMessage("*RequestTimout*NodeType*");

		// without the additional key the transport still rejects it
		var strictRead = () => section.ToTransportConfiguration();
		_ = strictRead.Should().Throw<InvalidOperationException>().WithMessage("*NodeType*");
	}

	[Test]
	public void TheTransportAndItsConfigurationAreSingletons()
	{
		using var provider = Provider(s => s.AddElasticTransport(new Uri("http://a:9200")));

		var transport = provider.GetRequiredService<ITransport>();

		_ = provider.GetRequiredService<ITransport>().Should().BeSameAs(transport);
		_ = transport.Configuration.Should().BeSameAs(provider.GetRequiredService<ITransportConfiguration>());
	}

	[Test]
	public void ConfigureRunsAfterTheSettingsAreRead()
	{
		using var provider = Provider(s => s.AddElasticTransport(
			Section(("Uri", "http://a:9200"), ("RequestTimeout", "00:00:07")),
			(_, descriptor) => descriptor.RequestTimeout(TimeSpan.FromSeconds(9))));

		_ = provider.GetRequiredService<ITransportConfiguration>().RequestTimeout.Should().Be(TimeSpan.FromSeconds(9));
	}

	[Test]
	public void KeyedTransportsAreSeparateAndTheDefaultOneIsLeftAlone()
	{
		using var provider = Provider(s => s
			.AddKeyedElasticTransport("orders", Section(("Uri", "http://orders:9200")))
			.AddKeyedElasticTransport("audit", new Uri("http://audit:9200")));

		var orders = provider.GetRequiredKeyedService<ITransport>("orders");
		var audit = provider.GetRequiredKeyedService<ITransport>("audit");

		_ = orders.Configuration.NodePool.Nodes.Single().Uri.Host.Should().Be("orders");
		_ = audit.Configuration.NodePool.Nodes.Single().Uri.Host.Should().Be("audit");
		_ = provider.GetRequiredKeyedService<ITransport>("orders").Should().BeSameAs(orders);
		_ = provider.GetService<ITransport>().Should().BeNull();
	}

	private sealed class TrackingPool(Uri uri) : SingleNodePool(uri)
	{
		public bool Disposed { get; private set; }

		protected override void Dispose(bool disposing)
		{
			Disposed = true;
			base.Dispose(disposing);
		}
	}

	[Test]
	public void TheContainerDisposesTheConfigurationAndSoTheNodePool()
	{
		var pool = new TrackingPool(new Uri("http://a:9200"));
		var provider = Provider(s => s.AddElasticTransport(_ => new TransportConfigurationDescriptor(pool)));
		_ = provider.GetRequiredService<ITransport>();

		provider.Dispose();

		_ = pool.Disposed.Should().BeTrue();
	}

	private sealed class Entry(LogLevel level, EventId id, string message, Exception? exception)
	{
		public LogLevel Level { get; } = level;
		public EventId Id { get; } = id;
		public string Message { get; } = message;
		public Exception? Exception { get; } = exception;
	}

	private sealed class CapturingLoggerFactory : ILoggerFactory, ILoggerProvider
	{
		public List<(string Category, Entry Entry)> Entries { get; } = [];

		public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, this);
		public void AddProvider(ILoggerProvider provider) { }
		public void Dispose() { }

		private sealed class CapturingLogger(string category, CapturingLoggerFactory owner) : ILogger
		{
			public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
			public bool IsEnabled(LogLevel logLevel) => true;

			public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			{
				lock (owner.Entries)
					owner.Entries.Add((category, new Entry(logLevel, eventId, formatter(state, exception), exception)));
			}
		}
	}

	private static ServiceProvider LoggingProvider(CapturingLoggerFactory logs, int statusCode, params string[] nodes) =>
		Provider(s =>
		{
			_ = s.AddSingleton<ILoggerFactory>(logs);
			_ = s.AddElasticTransport(_ => new TransportConfigurationDescriptor(
				new StaticNodePool(nodes.Select(n => new Uri(n)), randomize: false),
				new InMemoryRequestInvoker(null, statusCode: statusCode)).DisablePing());
		});

	[Test]
	public async Task ASuccessfulRequestIsLoggedAtDebugToTheTransportCategory()
	{
		var logs = new CapturingLoggerFactory();
		using var provider = LoggingProvider(logs, 200, "http://a:9200");

		_ = await provider.GetRequiredService<ITransport>().GetAsync<StringResponse>("/");

		var (category, entry) = logs.Entries.Should().ContainSingle().Which;
		_ = category.Should().Be("Elastic.Transport");
		_ = entry.Level.Should().Be(LogLevel.Debug);
		_ = entry.Id.Should().Be(TransportLoggingExtensions.RequestCompletedEventId);
		_ = entry.Message.Should().Contain("GET").And.Contain("200").And.Contain("0 failed attempts");
	}

	[Test]
	public async Task AFailedRequestAndTheNodesItTookOutAreLoggedAsWarnings()
	{
		var logs = new CapturingLoggerFactory();
		using var provider = LoggingProvider(logs, 503, "http://a:9200", "http://b:9200");

		_ = await provider.GetRequiredService<ITransport>().GetAsync<StringResponse>("/");

		_ = logs.Entries.Where(e => e.Entry.Id == TransportLoggingExtensions.NodeMarkedDeadEventId).Select(e => e.Entry.Level).Should().AllBeEquivalentTo(LogLevel.Warning).And.HaveCount(2);
		var request = logs.Entries.Single(e => e.Entry.Id == TransportLoggingExtensions.RequestCompletedEventId).Entry;
		_ = request.Level.Should().Be(LogLevel.Warning);
		_ = request.Message.Should().Contain("503");
	}

	[Test]
	public void DisableLoggingInTheConfigurationTurnsTheAdapterOff()
	{
		var logs = new CapturingLoggerFactory();
		using var provider = Provider(s =>
		{
			_ = s.AddSingleton<ILoggerFactory>(logs);
			_ = s.AddElasticTransport(Section(("Uri", "http://a:9200"), ("DisableLogging", "true")), (_, d) => { });
		});
		var transport = provider.GetRequiredService<ITransport>();

		_ = transport.Configuration.OnRequestCompleted.Should().BeNull();
		_ = transport.Configuration.OnNodeStateChanged.Should().BeNull();
		_ = logs.Entries.Should().BeEmpty();
	}
}
