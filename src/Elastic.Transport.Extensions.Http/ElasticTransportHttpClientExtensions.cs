// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Elastic.Transport.Extensions.Http;

/// <summary>Sends transport requests through <c>IHttpClientFactory</c>.</summary>
public static class ElasticTransportHttpClientExtensions
{
	/// <summary>The name of the <c>HttpClient</c> that the transport sends through, unless you pick another.</summary>
	public const string DefaultHttpClientName = "elastic-transport";

	// HttpRequestInvoker builds the handler from the connection settings of the transport (compression, connection limit, proxy, certificates,
	// DNS refresh). Its method is protected, so a subclass hands it to the factory as the primary handler of the named client.
	private sealed class PrimaryHandlerBuilder : HttpRequestInvoker
	{
		public HttpMessageHandler Build(ITransportConfiguration configuration) => CreateHttpClientHandler(new BoundConfiguration(configuration));
	}

	/// <summary>
	/// Adds a named <c>HttpClient</c> for the transport and returns its builder, so that you add handlers to it, such as
	/// <c>AddStandardResilienceHandler()</c> or <c>AddHttpMessageHandler</c>.
	/// </summary>
	/// <remarks>
	/// The primary handler is built from the registered <see cref="ITransportConfiguration"/>, which is how the settings of the transport (compression,
	/// <c>ConnectionLimit</c>, <c>Proxy</c>, certificates and <c>DnsRefreshTimeout</c>) still apply when the factory owns the handler.
	/// The handler lifetime is infinite: the primary handler replaces its own connections after <c>DnsRefreshTimeout</c>, which keeps DNS changes
	/// coming through without dropping the whole pool at once. Change it on the returned builder when you want the factory to rotate the handler.
	/// </remarks>
	/// <param name="services">The service collection.</param>
	/// <param name="name">The name of the client.</param>
	/// <param name="configuration">Finds the configuration of the transport that sends through this client. Defaults to the registered <see cref="ITransportConfiguration"/>.</param>
	public static IHttpClientBuilder AddElasticTransportHttpClient(
		this IServiceCollection services,
		string name = DefaultHttpClientName,
		Func<IServiceProvider, ITransportConfiguration>? configuration = null
	)
	{
		if (services is null)
			throw new ArgumentNullException(nameof(services));
		if (string.IsNullOrEmpty(name))
			throw new ArgumentException("A client needs a name.", nameof(name));

		return services
			.AddHttpClient(name)
			.SetHandlerLifetime(Timeout.InfiniteTimeSpan)
			.ConfigurePrimaryHttpMessageHandler(provider =>
			{
				var transportConfiguration = configuration is null ? provider.GetRequiredService<ITransportConfiguration>() : configuration(provider);
				using var builder = new PrimaryHandlerBuilder();
				return builder.Build(transportConfiguration);
			});
	}

	/// <summary>
	/// Creates the request invoker that sends through the handler pipeline of a named client. Put it in the configuration of the transport:
	/// <c>new TransportConfigurationDescriptor(pool, provider.CreateElasticHttpRequestInvoker())</c>.
	/// </summary>
	/// <param name="provider">The service provider that holds the client factory.</param>
	/// <param name="name">The name given to <see cref="AddElasticTransportHttpClient"/>.</param>
	public static HttpRequestInvoker CreateElasticHttpRequestInvoker(this IServiceProvider provider, string name = DefaultHttpClientName)
	{
		if (provider is null)
			throw new ArgumentNullException(nameof(provider));

		var handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>();
		return new HttpRequestInvoker(_ => handlers.CreateHandler(name));
	}
}
