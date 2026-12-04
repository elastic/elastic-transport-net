// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Microsoft.Extensions.Configuration;
using Nullean.Snapshots;
using Nullean.Snapshots.Http;
using Nullean.Snapshots.TUnit;

namespace Elastic.Transport.Journeys;

/// <summary>
/// Each <c>http/*.http</c> file is a journey: its requests are sent through a <see cref="DistributedTransport"/> on an
/// in-memory <see cref="Scenarios">cluster</c>, and the responses (with the audit trail of the transport in
/// <see cref="TransportHttpHandler.AuditHeader"/>) are compared with <c>.snapshots/http/*.verified.responses</c>.
/// A change in how the transport retries, fails over or sniffs shows up as a difference in the file. Accept an intended one
/// with <c>snap review</c>.
/// </summary>
public class InMemoryJourneys
{
	private static readonly Uri BaseAddress = new("http://journeys.invalid");

	[Test]
	[HttpFiles("http")]
	public Task Run(SnapshotFile file)
	{
		using var client = new HttpClient(new TransportHttpHandler(Scenarios.For(file.Name)), disposeHandler: true) { BaseAddress = BaseAddress };
		return HttpFileTest.RunAsync(file, new HttpFileSnapshotOptions { Client = client, Headers = [TransportHttpHandler.AuditHeader] });
	}

	/// <summary>
	/// The files of the real journeys are checked in memory too, against a cluster that answers everything with success: that
	/// they parse, resolve their variables and send what they should. What they find on a real cluster is for <see cref="RealJourneys"/>.
	/// </summary>
	[Test]
	[HttpFiles("http-real")]
	public Task RealFilesRunInMemory(SnapshotFile file)
	{
		using var client = new HttpClient(new TransportHttpHandler(Scenarios.For("real-files")), disposeHandler: true) { BaseAddress = BaseAddress };
		return HttpFileTest.RunAsync(
			file,
			new HttpFileSnapshotOptions
			{
				Client = client,
				Transcript = TranscriptMode.Off,
				Variables = new Dictionary<string, string> { ["index"] = RealJourneys.NewIndexName() }
			}
		);
	}
}

/// <summary>
/// The <c>http-real/*.http</c> files against a real cluster, such as an Elastic Cloud serverless project. Local and opt-in:
/// they run only with <c>JOURNEYS_REAL=1</c> and the user secrets <c>ServerlessUrl</c> and <c>ApiKey</c> of the id
/// <c>elastic-transport-net-journeys</c> (<c>mise run journeys:secrets</c> says how to set them), and are skipped otherwise,
/// so CI never reaches a cluster. Each run creates an index of its own and deletes it, and the responses are checked by the
/// <c>@expect</c> lines of the file, not compared with a verified file, because a real cluster's answers drift.
/// </summary>
public class RealJourneys
{
	public const string SecretsId = "elastic-transport-net-journeys";

	public static string NewIndexName() => $"journeys-{Guid.NewGuid():N}";

	[Test]
	[HttpFiles("http-real")]
	public async Task Run(SnapshotFile file)
	{
		if (Environment.GetEnvironmentVariable("JOURNEYS_REAL") != "1")
			Skip.Test("Set JOURNEYS_REAL=1 to run the journeys against a real cluster (mise run journeys:real)");

		var secrets = new ConfigurationBuilder().AddUserSecrets(SecretsId).Build();
		var url = secrets["ServerlessUrl"];
		var key = secrets["ApiKey"];
		if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key))
			Skip.Test($"Set the user secrets ServerlessUrl and ApiKey for the id {SecretsId} (mise run journeys:secrets)");

		var endpoint = new Uri(url!);
		var transport = new DistributedTransport(
			new TransportConfiguration(endpoint, new ApiKey(key!), Products.Elasticsearch.ElasticsearchProductRegistration.Default)
		);
		var index = NewIndexName();
		using var client = new HttpClient(new TransportHttpHandler(transport), disposeHandler: true) { BaseAddress = endpoint };
		try
		{
			await HttpFileTest.RunAsync(
				file,
				new HttpFileSnapshotOptions
				{
					Client = client,
					Transcript = TranscriptMode.Off,
					Variables = new Dictionary<string, string> { ["index"] = index }
				}
			);
		}
		finally
		{
			// the file deletes the index when it gets that far; this is for when it stopped before
			_ = await transport.RequestAsync<VoidResponse>(HttpMethod.DELETE, $"/{index}");
		}
	}
}
