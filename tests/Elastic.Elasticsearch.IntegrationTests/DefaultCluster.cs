// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Elasticsearch.Ephemeral;
using Elastic.Elasticsearch.Managed;
using Elastic.Transport;
using Elastic.Transport.Products.Elasticsearch;
using TUnit.Core.Interfaces;
using static Elastic.Elasticsearch.Ephemeral.ClusterAuthentication;

namespace Elastic.Elasticsearch.IntegrationTests;

/// <summary>
/// The ephemeral cluster the test classes share: downloaded and started before the first test of a class that asks for it and
/// stopped after the last one. Both clusters use the same port, so the test classes do not run alongside each other.
/// </summary>
public class DefaultCluster(EphemeralClusterConfiguration configuration)
	: EphemeralCluster<EphemeralClusterConfiguration>(configuration), IAsyncInitializer
{
	public DefaultCluster() : this(new EphemeralClusterConfiguration(Version) { StartingPortNumber = 9202, AutoWireKnownProxies = true }) { }

	protected static string Version => "8.7.0";

	public Task InitializeAsync() => Task.Run(() => Start(TimeSpan.FromMinutes(10)));

	public ITransport CreateClient()
	{
		var nodePool = new StaticNodePool(NodesUris());
		var settings = new TransportConfigurationDescriptor(nodePool, productRegistration: ElasticsearchProductRegistration.Default)
			.RequestTimeout(TimeSpan.FromSeconds(5))
			.OnRequestCompleted(d =>
			{
				try
				{
					TestContext.Current?.OutputWriter.WriteLine(d.DebugInformation);
				}
				catch
				{
					// ignored
				}
			})
			.EnableDebugMode();
		if (ClusterConfiguration.Features.HasFlag(ClusterFeatures.Security))
			settings = settings.Authentication(new BasicAuthentication(Admin.Username, Admin.Password));
		if (DetectedProxy != DetectedProxySoftware.None)
			settings = settings.Proxy(new Uri("http://localhost:8080"));
		if (ClusterConfiguration.Features.HasFlag(ClusterFeatures.SSL))
			settings = settings.ServerCertificateValidationCallback(CertificateValidations.AllowAll);

		return new DistributedTransport(settings);
	}
}

public class SecurityCluster : DefaultCluster
{
	public SecurityCluster() : base(new EphemeralClusterConfiguration(Version, ClusterFeatures.Security | ClusterFeatures.SSL | ClusterFeatures.XPack)
	{
		StartingPortNumber = 9202
	})
	{ }
}
