// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using Elastic.Transport.Diagnostics.Auditing;
using Microsoft.Extensions.Logging;

namespace Elastic.Transport.Extensions.DependencyInjection;

/// <summary>Sends what the transport reports through its callbacks to an <see cref="ILogger"/>.</summary>
public static class TransportLoggingExtensions
{
	/// <summary>The event id of a request that completed.</summary>
	public static readonly EventId RequestCompletedEventId = new(1, "RequestCompleted");

	/// <summary>The event id of a node taken out of rotation.</summary>
	public static readonly EventId NodeMarkedDeadEventId = new(2, "NodeMarkedDead");

	/// <summary>The event id of a node that is back in rotation.</summary>
	public static readonly EventId NodeRecoveredEventId = new(3, "NodeRecovered");

	private static readonly Action<ILogger, string, Uri?, int?, int, Exception?> RequestSucceeded = LoggerMessage.Define<string, Uri?, int?, int>(
		LogLevel.Debug,
		RequestCompletedEventId,
		"{Method} {Uri} answered {StatusCode} after {FailedAttempts} failed attempts"
	);

	private static readonly Action<ILogger, string, Uri?, int?, int, Exception?> RequestFailed = LoggerMessage.Define<string, Uri?, int?, int>(
		LogLevel.Warning,
		RequestCompletedEventId,
		"{Method} {Uri} failed with status {StatusCode} after {FailedAttempts} failed attempts"
	);

	private static readonly Action<ILogger, Uri, int, DateTimeOffset?, Exception?> NodeDead = LoggerMessage.Define<Uri, int, DateTimeOffset?>(
		LogLevel.Warning,
		NodeMarkedDeadEventId,
		"Node {Node} is out of rotation after {FailedAttempts} failed attempts in a row, and is tried again at {DeadUntil}"
	);

	private static readonly Action<ILogger, Uri, int, Exception?> NodeRecovered = LoggerMessage.Define<Uri, int>(
		LogLevel.Information,
		NodeRecoveredEventId,
		"Node {Node} answered again and is back in rotation, after {FailedAttempts} failed attempts"
	);

	/// <summary>
	/// Logs each completed request (<see cref="LogLevel.Debug"/> when it succeeded, <see cref="LogLevel.Warning"/> when it did not), each node that
	/// leaves the rotation (<see cref="LogLevel.Warning"/>) and each node that returns to it (<see cref="LogLevel.Information"/>).
	/// Logging of a level that is off costs a level check, and no allocation.
	/// </summary>
	/// <param name="descriptor">The configuration to add the logging to.</param>
	/// <param name="logger">Where the entries go.</param>
	public static T LogWith<T>(this T descriptor, ILogger logger) where T : TransportConfigurationDescriptorBase<T>
	{
		if (descriptor is null)
			throw new ArgumentNullException(nameof(descriptor));
		if (logger is null)
			throw new ArgumentNullException(nameof(logger));

		return descriptor.OnRequestCompleted(details => LogRequest(logger, details)).OnNodeStateChanged(change => LogNodeChange(logger, change));
	}

	internal static void LogRequest(ILogger logger, ApiCallDetails details)
	{
		var level = details.HasSuccessfulStatusCode ? LogLevel.Debug : LogLevel.Warning;
		if (!logger.IsEnabled(level))
			return;

		var failedAttempts = details.AuditTrail?.Count(audit => audit.Event is AuditEvent.BadResponse or AuditEvent.BadRequest or AuditEvent.PingFailure) ?? 0;
		if (details.HasSuccessfulStatusCode)
			RequestSucceeded(logger, details.HttpMethod.GetStringValue(), details.Uri, details.HttpStatusCode, failedAttempts, null);
		else
			RequestFailed(logger, details.HttpMethod.GetStringValue(), details.Uri, details.HttpStatusCode, failedAttempts, details.OriginalException);
	}

	internal static void LogNodeChange(ILogger logger, NodeStateChange change)
	{
		switch (change.Kind)
		{
			case NodeStateChangeKind.MarkedDead:
				if (logger.IsEnabled(LogLevel.Warning))
					NodeDead(logger, change.Node.Uri, change.FailedAttempts, change.DeadUntil, null);
				break;
			case NodeStateChangeKind.Recovered:
				if (logger.IsEnabled(LogLevel.Information))
					NodeRecovered(logger, change.Node.Uri, change.FailedAttempts, null);
				break;
		}
	}
}
