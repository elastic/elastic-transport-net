// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;

namespace Elastic.Transport.Extensions;

internal static class EnumExtensions
{
	/*
	 * Fields on enums are preserved but the compiler is too aggressive.
	 * Fixed in https://github.com/dotnet/runtime/pull/100814 (presumably .NET 9 or 10)
	 */
	[UnconditionalSuppressMessage("AssemblyLoadTrimming", "IL2075:DynamicallyAccessMembers", Justification = "Fields on enum are preserved by trimmer")]
	public static string GetEnumName<T>(this T e) where T : Enum =>
		// Reflection over the enum's fields ran for every enum value of every request (about 200 ns and 180 B). The
		// answer only depends on the value, so it is worked out once. Enum.Equals compares the type as well as the value.
		WireNames.GetOrAdd(e, static value => ResolveEnumName(value));

	private static readonly ConcurrentDictionary<Enum, string> WireNames = new();

	[UnconditionalSuppressMessage("AssemblyLoadTrimming", "IL2075:DynamicallyAccessMembers", Justification = "Fields on enum are preserved by trimmer")]
	private static string ResolveEnumName(Enum e)
	{
		var name = e.ToString();
		var attributes = e.GetType().GetField(name)?.GetCustomAttributes(typeof(EnumMemberAttribute), false);
		if (attributes is null || attributes.Length == 0)
			return name;

		var enumMember = attributes[0] as EnumMemberAttribute;
		return enumMember?.Value ?? name;
	}

}

internal static class Extensions
{
	[Obsolete("Please use the overload placing the enumerated array as out")]
	internal static bool HasAny<T>(this ICollection<T> list) => list != null && list.Count > 0;

	internal static bool HasAny<T>(this IEnumerable<T>? list, out T[]? enumerated)
	{
		enumerated = list == null ? null : (list as T[] ?? list.ToArray());
		return enumerated != null && enumerated.Length > 0;
	}

	internal static IEnumerable<T> DistinctByCustom<T, TKey>(this IEnumerable<T> items, Func<T, TKey> property) =>
		items.GroupBy(property).Select(x => x.First());

	internal static bool IsNullOrEmpty(this string? value) => string.IsNullOrEmpty(value);

	internal static string? Utf8String(this byte[]? bytes) => bytes == null ? null : Encoding.UTF8.GetString(bytes, 0, bytes.Length);

	internal static string? Utf8String(this MemoryStream? ms)
	{
		if (ms is null)
			return null;

		if (!ms.TryGetBuffer(out var buffer) || buffer.Array is null)
			return Encoding.UTF8.GetString(ms.ToArray());

		return Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count);
	}

	internal static byte[]? Utf8Bytes(this string? s) => s.IsNullOrEmpty() ? null : Encoding.UTF8.GetBytes(s!);

	private const long MillisecondsInADay = MillisecondsInAnHour * 24;
	private const long MillisecondsInAnHour = MillisecondsInAMinute * 60;
	private const long MillisecondsInAMinute = MillisecondsInASecond * 60;
	private const long MillisecondsInASecond = 1000;

	/// <summary>
	/// Formats <paramref name="timeSpan"/> as an Elasticsearch time value (<c>d</c>, <c>h</c>, <c>m</c>, <c>s</c> or <c>ms</c>):
	/// the largest unit that holds the value exactly, in whole numbers. Elasticsearch has no week unit, and a fraction rounded to
	/// two decimals (<c>1.14w</c> for eight days) is a different time than the one that was asked for.
	/// </summary>
	internal static string ToTimeUnit(this TimeSpan timeSpan)
	{
		var ms = (long)Math.Round(timeSpan.TotalMilliseconds, MidpointRounding.AwayFromZero);

		if (ms != 0 && ms % MillisecondsInADay == 0)
			return (ms / MillisecondsInADay).ToString(CultureInfo.InvariantCulture) + "d";
		if (ms != 0 && ms % MillisecondsInAnHour == 0)
			return (ms / MillisecondsInAnHour).ToString(CultureInfo.InvariantCulture) + "h";
		if (ms != 0 && ms % MillisecondsInAMinute == 0)
			return (ms / MillisecondsInAMinute).ToString(CultureInfo.InvariantCulture) + "m";
		if (ms != 0 && ms % MillisecondsInASecond == 0)
			return (ms / MillisecondsInASecond).ToString(CultureInfo.InvariantCulture) + "s";

		return ms.ToString(CultureInfo.InvariantCulture) + "ms";
	}

	internal static Exception? AsAggregateOrFirst(this IEnumerable<Exception>? exceptions)
	{
		var es = exceptions as Exception[] ?? exceptions?.ToArray();
		if (es == null || es.Length == 0)
			return null;

		return es.Length == 1 ? es[0] : new AggregateException(es);
	}

}
