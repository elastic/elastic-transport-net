// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Elastic.Transport.Products;
using Microsoft.Extensions.Configuration;

namespace Elastic.Transport.Extensions.DependencyInjection;

/// <summary>
/// Reads a transport configuration from an <see cref="IConfiguration"/> section by hand, key by key. The binder of
/// <c>Microsoft.Extensions.Configuration</c> uses reflection, which a trimmed or native AOT application cannot rely on, and it ignores a key it does not
/// know, so a misspelled <c>RequestTimout</c> would pass without a word. Here an unknown key is an error.
/// </summary>
internal static class TransportConfigurationReader
{
	private const string UriKey = "Uri";
	private const string NodesKey = "Nodes";
	private const string CloudIdKey = "CloudId";
	private const string ApiKeyKey = "ApiKey";
	private const string UsernameKey = "Username";
	private const string PasswordKey = "Password";
	private const string SniffingKey = "Sniffing";
	private const string DisableLoggingKey = "DisableLogging";

	private static readonly string[] Keys =
	[
		UriKey,
		NodesKey,
		CloudIdKey,
		ApiKeyKey,
		UsernameKey,
		PasswordKey,
		SniffingKey,
		nameof(TransportConfigurationDescriptor.RequestTimeout),
		nameof(TransportConfigurationDescriptor.PingTimeout),
		nameof(TransportConfigurationDescriptor.DeadTimeout),
		nameof(TransportConfigurationDescriptor.MaxDeadTimeout),
		nameof(TransportConfigurationDescriptor.MaxRetryTimeout),
		nameof(TransportConfigurationDescriptor.DnsRefreshTimeout),
		nameof(TransportConfigurationDescriptor.SniffLifeSpan),
		nameof(TransportConfigurationDescriptor.MaximumRetries),
		nameof(TransportConfigurationDescriptor.ConnectionLimit),
		nameof(TransportConfigurationDescriptor.EnableHttpCompression),
		nameof(TransportConfigurationDescriptor.DisableAuditTrail),
		nameof(TransportConfigurationDescriptor.DisablePing),
		nameof(TransportConfigurationDescriptor.DisableMetaHeader),
		nameof(TransportConfigurationDescriptor.ThrowExceptions),
		nameof(TransportConfigurationDescriptor.SniffOnStartup),
		nameof(TransportConfigurationDescriptor.SniffOnConnectionFault),
		nameof(TransportConfigurationDescriptor.CertificateFingerprint),
		nameof(TransportConfigurationDescriptor.Proxy),
		DisableLoggingKey
	];

	/// <summary>Whether the section turns the logging adapter off.</summary>
	public static bool LoggingDisabled(IConfiguration section) => Bool(section, DisableLoggingKey) ?? false;

	public static TransportConfigurationDescriptor Read(
		IConfiguration section,
		ProductRegistration? productRegistration,
		IRequestInvoker? invoker = null,
		IEnumerable<string>? additionalKeys = null
	)
	{
		var extra = additionalKeys?.ToArray() ?? [];
		var unknown = section
			.GetChildren()
			.Select(c => c.Key)
			.Where(k => !Keys.Contains(k, StringComparer.OrdinalIgnoreCase) && !extra.Contains(k, StringComparer.OrdinalIgnoreCase))
			.ToArray();
		if (unknown.Length > 0)
		{
			throw new InvalidOperationException(
				$"The transport configuration at '{Path(section)}' has keys that the transport does not know: {string.Join(", ", unknown)}. The keys are: {string.Join(", ", Keys.Concat(extra))}."
			);
		}

		var apiKey = section[ApiKeyKey];
		var username = section[UsernameKey];
		var password = section[PasswordKey];
		if (apiKey is not null && (username is not null || password is not null))
			throw new InvalidOperationException($"The transport configuration at '{Path(section)}' sets both ApiKey and Username/Password. Set one.");
		if ((username is null) != (password is null))
			throw new InvalidOperationException($"The transport configuration at '{Path(section)}' sets only one of Username and Password. Set both.");

		AuthorizationHeader? authentication = apiKey is not null
			? new ApiKey(apiKey)
			: username is not null ? new BasicAuthentication(username, password!) : null;

		var descriptor = CreateDescriptor(section, productRegistration, authentication, invoker);

		// a cloud pool carries its credentials; any other pool gets them as a header
		if (authentication is not null && section[CloudIdKey] is null)
			descriptor.Authentication(authentication);

		if (Time(section, nameof(TransportConfigurationDescriptor.RequestTimeout)) is { } requestTimeout)
			descriptor.RequestTimeout(requestTimeout);
		if (Time(section, nameof(TransportConfigurationDescriptor.PingTimeout)) is { } pingTimeout)
			descriptor.PingTimeout(pingTimeout);
		if (Time(section, nameof(TransportConfigurationDescriptor.DeadTimeout)) is { } deadTimeout)
			descriptor.DeadTimeout(deadTimeout);
		if (Time(section, nameof(TransportConfigurationDescriptor.MaxDeadTimeout)) is { } maxDeadTimeout)
			descriptor.MaxDeadTimeout(maxDeadTimeout);
		if (Time(section, nameof(TransportConfigurationDescriptor.MaxRetryTimeout)) is { } maxRetryTimeout)
			descriptor.MaxRetryTimeout(maxRetryTimeout);
		if (Time(section, nameof(TransportConfigurationDescriptor.DnsRefreshTimeout)) is { } dnsRefreshTimeout)
			descriptor.DnsRefreshTimeout(dnsRefreshTimeout);
		if (Time(section, nameof(TransportConfigurationDescriptor.SniffLifeSpan)) is { } sniffLifeSpan)
			descriptor.SniffLifeSpan(sniffLifeSpan);
		if (Int(section, nameof(TransportConfigurationDescriptor.MaximumRetries)) is { } maximumRetries)
			descriptor.MaximumRetries(maximumRetries);
		if (Int(section, nameof(TransportConfigurationDescriptor.ConnectionLimit)) is { } connectionLimit)
			descriptor.ConnectionLimit(connectionLimit);
		if (Bool(section, nameof(TransportConfigurationDescriptor.EnableHttpCompression)) is { } compression)
			descriptor.EnableHttpCompression(compression);
		if (Bool(section, nameof(TransportConfigurationDescriptor.DisableAuditTrail)) is { } disableAuditTrail)
			descriptor.DisableAuditTrail(disableAuditTrail);
		if (Bool(section, nameof(TransportConfigurationDescriptor.DisablePing)) is { } disablePing)
			descriptor.DisablePing(disablePing);
		if (Bool(section, nameof(TransportConfigurationDescriptor.DisableMetaHeader)) is { } disableMetaHeader)
			descriptor.DisableMetaHeader(disableMetaHeader);
		if (Bool(section, nameof(TransportConfigurationDescriptor.ThrowExceptions)) is { } throwExceptions)
			descriptor.ThrowExceptions(throwExceptions);
		if (Bool(section, nameof(TransportConfigurationDescriptor.SniffOnStartup)) is { } sniffOnStartup)
			descriptor.SniffOnStartup(sniffOnStartup);
		if (Bool(section, nameof(TransportConfigurationDescriptor.SniffOnConnectionFault)) is { } sniffOnFault)
			descriptor.SniffOnConnectionFault(sniffOnFault);
		if (section[nameof(TransportConfigurationDescriptor.CertificateFingerprint)] is { Length: > 0 } fingerprint)
			descriptor.CertificateFingerprint(fingerprint);
		if (section[nameof(TransportConfigurationDescriptor.Proxy)] is { Length: > 0 } proxy)
			descriptor.Proxy(ParseUri(section, nameof(TransportConfigurationDescriptor.Proxy), proxy));

		return descriptor;
	}

	private static TransportConfigurationDescriptor CreateDescriptor(
		IConfiguration section,
		ProductRegistration? productRegistration,
		AuthorizationHeader? authentication,
		IRequestInvoker? invoker
	)
	{
		var cloudId = section[CloudIdKey];
		var uri = section[UriKey];
		var nodes = section
			.GetSection(NodesKey)
			.GetChildren()
			.Select(c => c.Value)
			.Where(v => !string.IsNullOrWhiteSpace(v))
			.Select(v => ParseUri(section, NodesKey, v!))
			.ToList();

		var chosen = (cloudId is not null ? 1 : 0) + (uri is not null ? 1 : 0) + (nodes.Count > 0 ? 1 : 0);
		if (chosen != 1)
			throw new InvalidOperationException($"The transport configuration at '{Path(section)}' must set exactly one of CloudId, Uri and Nodes.");

		if (cloudId is not null)
		{
			if (authentication is null)
				throw new InvalidOperationException(
					$"The transport configuration at '{Path(section)}' sets a CloudId, which needs an ApiKey or a Username and Password."
				);

			return new TransportConfigurationDescriptor(new CloudNodePool(cloudId, authentication), invoker, productRegistration: productRegistration);
		}

		if (uri is not null)
			nodes.Add(ParseUri(section, UriKey, uri));

		var sniffing = Bool(section, SniffingKey) ?? false;
		NodePool pool = (nodes.Count, sniffing) switch
		{
			(1, false) => new SingleNodePool(nodes[0]),
			(_, true) => new SniffingNodePool(nodes),
			_ => new StaticNodePool(nodes)
		};

		return new TransportConfigurationDescriptor(pool, invoker, productRegistration: productRegistration);
	}

	private static string Path(IConfiguration section) => section is IConfigurationSection s ? s.Path : "(root)";

	private static Uri ParseUri(IConfiguration section, string key, string value) =>
		Uri.TryCreate(value, UriKind.Absolute, out var uri)
			? uri
			: throw new InvalidOperationException($"The transport configuration at '{Path(section)}' has '{value}' for {key}, which is not an absolute URI.");

	private static TimeSpan? Time(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time)
				? time
				: throw new InvalidOperationException(
					$"The transport configuration at '{Path(section)}' has '{value}' for {key}, which is not a time span such as 00:00:30."
				)
			: null;

	private static int? Int(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
				? number
				: throw new InvalidOperationException($"The transport configuration at '{Path(section)}' has '{value}' for {key}, which is not a whole number.")
			: null;

	private static bool? Bool(IConfiguration section, string key) =>
		section[key] is { Length: > 0 } value
			? bool.TryParse(value, out var flag)
				? flag
				: throw new InvalidOperationException($"The transport configuration at '{Path(section)}' has '{value}' for {key}, which is not true or false.")
			: null;
}
