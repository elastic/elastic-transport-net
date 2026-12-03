// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Elastic.Transport;

/// <summary>
/// Argument checks, written once. The compiler passes the expression of the argument as its name, so a check is one call
/// that cannot name the wrong parameter, and the same on every target framework.
/// </summary>
internal static class Verify
{
	/// <summary>
	/// Throws an <see cref="ArgumentNullException"/> named after the argument when <paramref name="value"/> is null, with
	/// <paramref name="message"/> when there is one. Returns the value, so a field can be set with the check:
	/// <c>_stream = Verify.NotNull(stream);</c>
	/// </summary>
	/// <param name="value">The argument to check.</param>
	/// <param name="message">What to tell the caller beyond the name, or null for the standard message.</param>
	/// <param name="paramName">Filled in by the compiler; pass it only when the argument is not a plain parameter.</param>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	public static T NotNull<T>([NotNull] T? value, string? message = null, [CallerArgumentExpression(nameof(value))] string? paramName = null)
		where T : class
	{
		if (value is null)
			ThrowNull(paramName, message);
		return value;
	}

	/// <summary>
	/// Throws an <see cref="ArgumentNullException"/> when <paramref name="value"/> is null, and an
	/// <see cref="ArgumentException"/> when it has no items.
	/// </summary>
	/// <param name="value">The argument to check.</param>
	/// <param name="paramName">Filled in by the compiler; pass it when the checked value is not the argument itself.</param>
	public static void NotEmpty<T>([NotNull] IEnumerable<T>? value, [CallerArgumentExpression(nameof(value))] string? paramName = null)
	{
		if (value is null)
			ThrowNull(paramName, null);
		if (!value.Any())
			throw new ArgumentException("Argument can not be an empty collection", paramName);
	}

	// kept out of line so the check that is called on every construction stays small enough to inline
	[DoesNotReturn]
	private static void ThrowNull(string? paramName, string? message) =>
		throw (message is null ? new ArgumentNullException(paramName) : new ArgumentNullException(paramName, message));
}
