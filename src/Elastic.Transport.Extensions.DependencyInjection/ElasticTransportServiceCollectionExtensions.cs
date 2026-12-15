// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using Elastic.Transport.Products;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Elastic.Transport.Extensions.DependencyInjection;

/// <summary>Registers the transport with <see cref="IServiceCollection"/>.</summary>
/// <remarks>
/// Each registration adds a singleton <see cref="ITransportConfiguration"/> and a singleton <see cref="ITransport"/> that uses it. The container disposes
/// the configuration, which disposes the node pool and the request invoker, when it is disposed. Requests and node changes are logged to the
/// <c>Elastic.Transport</c> category unless the configuration says <c>DisableLogging</c>.
/// </remarks>
public static class ElasticTransportServiceCollectionExtensions
{
	/// <summary>The logger category that the transport logs to.</summary>
	public const string LoggerCategory = "Elastic.Transport";

	/// <summary>Registers a transport that is configured from an <see cref="IConfiguration"/> section.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="configuration">The section that holds the transport settings, for example <c>builder.Configuration.GetSection("Elastic")</c>.</param>
	/// <param name="configure">Changes the configuration after it is read, with access to the services. Optional.</param>
	/// <param name="productRegistration">The product the transport talks to. Defaults to the transport's own default.</param>
	public static IServiceCollection AddElasticTransport(
		this IServiceCollection services,
		IConfiguration configuration,
		Action<IServiceProvider, TransportConfigurationDescriptor>? configure = null,
		ProductRegistration? productRegistration = null
	) =>
		Register(
			services,
			null,
			_ => TransportConfigurationReader.Read(configuration, productRegistration),
			TransportConfigurationReader.LoggingDisabled(configuration),
			configure
		);

	/// <summary>Registers a transport for a single node.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="node">The address of the node.</param>
	/// <param name="configure">Changes the configuration, with access to the services. Optional.</param>
	/// <param name="productRegistration">The product the transport talks to. Defaults to the transport's own default.</param>
	public static IServiceCollection AddElasticTransport(
		this IServiceCollection services,
		Uri node,
		Action<IServiceProvider, TransportConfigurationDescriptor>? configure = null,
		ProductRegistration? productRegistration = null
	) => Register(services, null, _ => new TransportConfigurationDescriptor(node, productRegistration), false, configure);

	/// <summary>Registers a transport whose configuration you create, for a node pool, request invoker or serializer of your own.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="create">Creates the configuration. The container owns it from then on and disposes it.</param>
	/// <param name="configure">Changes the configuration after it is created, with access to the services. Optional.</param>
	public static IServiceCollection AddElasticTransport(
		this IServiceCollection services,
		Func<IServiceProvider, TransportConfigurationDescriptor> create,
		Action<IServiceProvider, TransportConfigurationDescriptor>? configure = null
	) => Register(services, null, create ?? throw new ArgumentNullException(nameof(create)), false, configure);

	/// <summary>Registers a transport under a key, for an application that talks to more than one cluster. Resolve it with <c>[FromKeyedServices]</c>.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="serviceKey">The key of the registration.</param>
	/// <param name="configuration">The section that holds the transport settings.</param>
	/// <param name="configure">Changes the configuration after it is read, with access to the services. Optional.</param>
	/// <param name="productRegistration">The product the transport talks to. Defaults to the transport's own default.</param>
	public static IServiceCollection AddKeyedElasticTransport(
		this IServiceCollection services,
		object serviceKey,
		IConfiguration configuration,
		Action<IServiceProvider, TransportConfigurationDescriptor>? configure = null,
		ProductRegistration? productRegistration = null
	) =>
		Register(
			services,
			serviceKey ?? throw new ArgumentNullException(nameof(serviceKey)),
			_ => TransportConfigurationReader.Read(configuration, productRegistration),
			TransportConfigurationReader.LoggingDisabled(configuration),
			configure
		);

	/// <summary>Registers a transport for a single node under a key.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="serviceKey">The key of the registration.</param>
	/// <param name="node">The address of the node.</param>
	/// <param name="configure">Changes the configuration, with access to the services. Optional.</param>
	/// <param name="productRegistration">The product the transport talks to. Defaults to the transport's own default.</param>
	public static IServiceCollection AddKeyedElasticTransport(
		this IServiceCollection services,
		object serviceKey,
		Uri node,
		Action<IServiceProvider, TransportConfigurationDescriptor>? configure = null,
		ProductRegistration? productRegistration = null
	) =>
		Register(
			services,
			serviceKey ?? throw new ArgumentNullException(nameof(serviceKey)),
			_ => new TransportConfigurationDescriptor(node, productRegistration),
			false,
			configure
		);

	/// <summary>Registers a transport under a key, with a configuration that you create.</summary>
	/// <param name="services">The service collection.</param>
	/// <param name="serviceKey">The key of the registration.</param>
	/// <param name="create">Creates the configuration. The container owns it from then on and disposes it.</param>
	/// <param name="configure">Changes the configuration after it is created, with access to the services. Optional.</param>
	public static IServiceCollection AddKeyedElasticTransport(
		this IServiceCollection services,
		object serviceKey,
		Func<IServiceProvider, TransportConfigurationDescriptor> create,
		Action<IServiceProvider, TransportConfigurationDescriptor>? configure = null
	) =>
		Register(
			services,
			serviceKey ?? throw new ArgumentNullException(nameof(serviceKey)),
			create ?? throw new ArgumentNullException(nameof(create)),
			false,
			configure
		);

	/// <summary>
	/// Reads a transport configuration from an <see cref="IConfiguration"/> section, with a request invoker of your own. Pass the result from the
	/// <c>create</c> function of <c>AddElasticTransport</c> when the settings come from a file and the way requests are sent does not.
	/// </summary>
	/// <param name="configuration">The section that holds the transport settings.</param>
	/// <param name="invoker">The invoker that sends the requests. Defaults to the transport's own.</param>
	/// <param name="productRegistration">The product the transport talks to. Defaults to the transport's own default.</param>
	public static TransportConfigurationDescriptor ToTransportConfiguration(
		this IConfiguration configuration,
		IRequestInvoker? invoker = null,
		ProductRegistration? productRegistration = null
	) => TransportConfigurationReader.Read(configuration ?? throw new ArgumentNullException(nameof(configuration)), productRegistration, invoker);

	/// <summary>
	/// Reads a transport configuration from an <see cref="IConfiguration"/> section that also holds keys of the caller's own. A package that wraps the
	/// transport passes its keys here, reads them itself, and leaves the rest to the transport. Any other key is still an error.
	/// </summary>
	/// <param name="configuration">The section that holds the transport settings and the additional keys.</param>
	/// <param name="additionalKeys">The keys, besides the transport's own, that the section may hold. They are matched without regard to case.</param>
	/// <param name="invoker">The invoker that sends the requests. Defaults to the transport's own.</param>
	/// <param name="productRegistration">The product the transport talks to. Defaults to the transport's own default.</param>
	public static TransportConfigurationDescriptor ToTransportConfiguration(
		this IConfiguration configuration,
		IEnumerable<string> additionalKeys,
		IRequestInvoker? invoker = null,
		ProductRegistration? productRegistration = null
	) =>
		TransportConfigurationReader.Read(
			configuration ?? throw new ArgumentNullException(nameof(configuration)),
			productRegistration,
			invoker,
			additionalKeys ?? throw new ArgumentNullException(nameof(additionalKeys))
		);

	private static IServiceCollection Register(
		IServiceCollection services,
		object? key,
		Func<IServiceProvider, TransportConfigurationDescriptor> create,
		bool disableLogging,
		Action<IServiceProvider, TransportConfigurationDescriptor>? configure
	)
	{
		if (services is null)
			throw new ArgumentNullException(nameof(services));

		TransportConfigurationDescriptor Build(IServiceProvider provider)
		{
			var descriptor = create(provider);
			if (!disableLogging && provider.GetService<ILoggerFactory>() is { } loggerFactory)
				_ = descriptor.LogWith(loggerFactory.CreateLogger(LoggerCategory));
			configure?.Invoke(provider, descriptor);
			return descriptor;
		}

		if (key is null)
		{
			_ = services.AddSingleton<ITransportConfiguration>(Build);
			_ = services.AddSingleton<ITransport>(p => new DistributedTransport(p.GetRequiredService<ITransportConfiguration>()));
		}
		else
		{
			_ = services.AddKeyedSingleton<ITransportConfiguration>(key, (p, _) => Build(p));
			_ = services.AddKeyedSingleton<ITransport>(key, (p, k) => new DistributedTransport(p.GetRequiredKeyedService<ITransportConfiguration>(k)));
		}

		return services;
	}
}
