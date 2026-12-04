// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport.Diagnostics;
using Elastic.Transport.Products.Elasticsearch;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>
/// What a caller sees when it hands a public or internal entry point a null: the exception type, the parameter name and,
/// where there is one, the message. These were written against the checks as they were written by hand, and keep them the
/// same when the checks are written once.
/// </summary>
public class ArgumentCheckTests
{
	// holds nothing that needs disposing: a node pool and defaults
#pragma warning disable TUnit0023
	private static readonly ITransportConfiguration Configuration = new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")));
#pragma warning restore TUnit0023

	private static void Rejects(Action action, string parameter) => action.Should().Throw<ArgumentNullException>().WithParameterName(parameter);

	[Test]
	public void RequestConfigurationRejectsANullConfig() => Rejects(() => _ = new RequestConfiguration(null!), "config");

	[Test]
	public void RequestConfigurationDescriptorRejectsANullConfig() => Rejects(() => _ = new RequestConfigurationDescriptor(null!), "config");

	[Test]
	public void TransportConfigurationRejectsANullConfig() => Rejects(() => _ = new TransportConfiguration((ITransportConfiguration)null!), "config");

	[Test]
	public void TransportConfigurationDescriptorRejectsANullConfig() =>
		Rejects(() => _ = new TransportConfigurationDescriptor((ITransportConfiguration)null!), "config");

	[Test]
	public void DistributedTransportRejectsANullConfiguration() => Rejects(() => _ = new DistributedTransport(null!), "configuration");

	[Test]
	public void SniffParserRejectsANullAddress() => Rejects(() => SniffParser.ParseToUri(null!, false), "boundAddress");

	[Test]
	public void UrlFormatterRejectsANullArgument() => Rejects(() => new UrlFormatter(Configuration).Format("x", null, null), "arg");

	[Test]
	public void UrlFormatterRejectsAnEmptyValueForAFormat() =>
		new Action(() => new UrlFormatter(Configuration).Format("x", string.Empty, null))
			.Should()
			.Throw<ArgumentException>()
			.Which
			.Message
			.Should()
			.Contain("is null or empty");

	[Test]
	public void StreamHandlerRejectsANullSyncWriterWithItsMessage() =>
		new Action(() => PostData.StreamHandler(0, null!, (_, _, _) => Task.CompletedTask))
			.Should()
			.Throw<ArgumentNullException>()
			.WithParameterName("syncWriter")
			.Where(e => e.Message.Contains("PostData.StreamHandler needs to handle both synchronous and async paths"));

	[Test]
	public void StreamHandlerRejectsANullAsyncWriterWithItsMessage() =>
		new Action(
			() => PostData.StreamHandler(
				0,
				(_, _) =>
				{ },
				null!
			)
		)
			.Should()
			.Throw<ArgumentNullException>()
			.WithParameterName("asyncWriter")
			.Where(e => e.Message.Contains("PostData.StreamHandler needs to handle both synchronous and async paths"));

#if NET10_0_OR_GREATER
	[Test]
	public void PipeReaderRejectsANullReader() => Rejects(() => PostData.PipeReader(null!), "pipeReader");

	[Test]
	public void PipeWriterRejectsANullWriterWithItsMessage() =>
		new Action(() => PostData.PipeWriter(0, null!))
			.Should().Throw<ArgumentNullException>()
			.WithParameterName("asyncWriter")
			.Where(e => e.Message.Contains("PostData.PipeWriter requires an async writer handler"));

	[Test]
	public void PipeResponseRejectsANullStream() => Rejects(() => _ = new PipeResponse(null!, null), "responseStream");
#endif

	[Test]
	public void StreamResponseRejectsANullStream() => Rejects(() => _ = new StreamResponse(null!, null), "responseStream");

#if !NETFRAMEWORK
	// the HttpClient plumbing is not built for .NET Framework, which uses HttpWebRequest
	[Test]
	public void NonCapturingTimerRejectsANullCallback() =>
		Rejects(() => NonCapturingTimer.Create(null!, new object(), TimeSpan.Zero, TimeSpan.FromSeconds(1)), "callback");

	[Test]
	public void TheHttpClientFactoryRejectsANullBoundConfiguration() =>
		Rejects(() => new BoundConfigurationHttpClientFactory(_ => new HttpClientHandler()).CreateClient(null!), "boundConfiguration");
#endif

	[Test]
	public void ASingleActionObserverRejectsANullAction() => Rejects(() => _ = new SingleObserver(null!), "onNext");

	[Test]
	public void ADoubleActionObserverRejectsANullStartOrEndAction()
	{
		Rejects(
			() => _ = new DoubleObserver(null!, _ =>
			{ }),
			"onNextStart"
		);
		Rejects(
			() => _ = new DoubleObserver(
				_ =>
				{ },
				null!
			),
			"onNextEnd"
		);
	}

	[Test]
	public void AStaticNodePoolRejectsAnEmptyListOfNodes() =>
		new Action(() => _ = new StaticNodePool(new List<Node>()))
			.Should()
			.Throw<ArgumentException>()
			.WithParameterName("nodes")
			.Where(e => e.Message.Contains("Argument can not be an empty collection"));

	// Not the parameter's own name: ToList() throws before the check that names it, with the name LINQ gives it.
	// It is kept as it is; saying "nodes" would be a change to what is reported, not a refactor.
	[Test]
	public void AStaticNodePoolReportsANullListOfNodesAsSource() => Rejects(() => _ = new StaticNodePool((IEnumerable<Node>)null!), "source");

	private sealed class SingleObserver(Action<KeyValuePair<string, int>> onNext) : TypedDiagnosticObserver<int>(onNext);

	private sealed class DoubleObserver(Action<KeyValuePair<string, int>> start, Action<KeyValuePair<string, int>> end) : TypedDiagnosticObserver<int, int>(
		start,
		end
	);
}
