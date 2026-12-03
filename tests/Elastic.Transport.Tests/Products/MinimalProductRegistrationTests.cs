// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Elastic.Transport.Products;
using FluentAssertions;
using Xunit;

namespace Elastic.Transport.Tests.Products;

/// <summary>A product that neither pings nor sniffs only has to say so by saying nothing: the members have defaults.</summary>
public class MinimalProductRegistrationTests
{
	private static readonly Uri[] TwoNodes = [new("http://localhost:9200"), new("http://localhost:9201")];

	[Fact]
	public void PingAndSniffAreOffByDefault()
	{
		var product = new MinimalProduct();

		product.SupportsPing.Should().BeFalse();
		product.SupportsSniff.Should().BeFalse();
		product.SniffOrder(new Node(TwoNodes[0])).Should().Be(-1);
	}

	[Fact]
	public async Task AskingAMinimalProductToPingOrSniffSaysWhatIsMissing()
	{
		var product = new MinimalProduct();
		var node = new Node(TwoNodes[0]);
		var invoker = new InMemoryRequestInvoker();
		var config = new TransportConfiguration(new SingleNodePool(TwoNodes[0]), invoker, productRegistration: product);
		var endpoint = new Endpoint(new EndpointPath(HttpMethod.GET, "/"), node);
		var bound = new BoundConfiguration(config, null);

		Action[] calls =
		[
			() => product.CreatePingEndpoint(node, config),
			() => product.Ping(invoker, endpoint, bound),
			() => product.CreateSniffEndpoint(node, config, config),
			() => product.Sniff(invoker, false, endpoint, bound)
		];
		foreach (var call in calls)
			call.Should().Throw<NotSupportedException>().Which.Message.Should().Contain("minimal").And.Contain("does not support");

		_ = await new Func<Task>(() => product.PingAsync(invoker, endpoint, bound, default)).Should().ThrowAsync<NotSupportedException>();
		_ = await new Func<Task>(() => product.SniffAsync(invoker, false, endpoint, bound, default)).Should().ThrowAsync<NotSupportedException>();
	}

	[Fact]
	public async Task ARequestOverSeveralNodesNeverPingsOrSniffsAMinimalProduct()
	{
		var invoker = new InMemoryRequestInvoker();
		var config = new TransportConfiguration(new StaticNodePool(TwoNodes), invoker, productRegistration: new MinimalProduct());
		var transport = new DistributedTransport(config);

		var response = await transport.RequestAsync<StringResponse>(HttpMethod.GET, "/");
		var sync = transport.Request<StringResponse>(HttpMethod.GET, "/");

		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		sync.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}

	/// <summary>Implements only what has no default.</summary>
	private sealed class MinimalProduct : ProductRegistration
	{
		private readonly DefaultProductRegistration _defaults = DefaultProductRegistration.Default;

		public override string Name => "minimal";
		public override string ServiceIdentifier => "min";
		public override string DefaultContentType => null;
		public override HeadersList ResponseHeadersToParse => _defaults.ResponseHeadersToParse;
		public override bool NodePredicate(Node node) => true;
		public override bool HttpStatusCodeClassifier(HttpMethod method, int statusCode) => statusCode is >= 200 and < 300;
		public override bool TryGetServerErrorReason<TResponse>(TResponse response, out string reason)
		{
			reason = null;
			return false;
		}
		public override MetaHeaderProvider MetaHeaderProvider => _defaults.MetaHeaderProvider;
		public override string ProductAssemblyVersion => "1.0.0";
		public override IReadOnlyDictionary<string, object> DefaultOpenTelemetryAttributes => null;
		public override IReadOnlyCollection<string> DefaultHeadersToParse() => [];
		public override Dictionary<string, object> ParseOpenTelemetryAttributesFromApiCallDetails(ApiCallDetails callDetails) => null;
	}
}
