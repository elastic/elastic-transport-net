// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

//This is nancyfx's dynamicdictionary
//it is slightly modified to add the ability to chain dynamic property access of arbitrary depth
//without binding on null ref errors in between.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Dynamic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elastic.Transport.Extensions;

// ReSharper disable ArrangeMethodOrOperatorBody
// ReSharper disable RemoveRedundantBraces
// ReSharper disable ArrangeAccessorOwnerBody

namespace Elastic.Transport;

/// <summary>
/// A dictionary that supports dynamic access.
/// </summary>
[UnconditionalSuppressMessage("AotAnalysis", "IL3050:RequiresDynamicCode", Justification = "Manually verified")]
public sealed partial class DynamicDictionary : DynamicObject, IEquatable<DynamicDictionary>, IDictionary<string, DynamicValue>
{
	private readonly IDictionary<string, DynamicValue> _backingDictionary = new Dictionary<string, DynamicValue>(StringComparer.OrdinalIgnoreCase);

	/// <summary>
	/// Gets the number of elements contained in the <see cref="DynamicDictionary" />.
	/// </summary>
	/// <returns>The number of elements contained in the <see cref="DynamicDictionary" />.</returns>
	public int Count => _backingDictionary.Count;

	/// <summary>
	/// Creates a new instance of Dictionary{String,Object} using the keys and underlying object values of this DynamicDictionary instance's key values.
	/// </summary>
	/// <returns></returns>
	public Dictionary<string, object?> ToDictionary() =>
		_backingDictionary.ToDictionary(
			kv => kv.Key,
			kv => kv.Value.Value is JsonElement e ? DynamicValue.ConsumeJsonElement(typeof(object), e) : kv.Value.Value
		);

	/// <summary>
	/// Returns an empty dynamic dictionary.
	/// </summary>
	/// <value>A <see cref="DynamicDictionary" /> instance.</value>
	public static DynamicDictionary Empty => new();

	/// <summary>
	/// Gets a value indicating whether the <see cref="DynamicDictionary" /> is read-only.
	/// </summary>
	/// <returns>Always returns <see langword="false" />.</returns>
	public bool IsReadOnly => false;

#if NET
	[GeneratedRegex(@"(?<!\\)\.")]
	private static partial Regex SplitRegexGen();

	private static readonly Regex SplitRegex = SplitRegexGen();
#else
	private static readonly Regex SplitRegex = new(@"(?<!\\)\.");
#endif

	/// <summary>
	/// Traverses data using path notation.
	/// <para><c>e.g some.deep.nested.json.path</c></para>
	/// <para></para>
	/// <para> A special lookup is available for ANY key <c>_arbitrary_key_</c> <c>e.g some.deep._arbitrary_key_.json.path</c> which will traverse into the first key</para>
	/// <para> If <c>_arbitrary_key_</c> is the last value it will return the key name</para>
	/// <para></para>
	/// </summary>
	/// <param name="path">path into the stored object, keys are separated with a dot and the last key is returned as T</param>
	/// <typeparam name="T"></typeparam>
	/// <returns>T or default</returns>
	public T Get<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(string? path)
	{
		if (path is null)
			return default!;

		var split = SplitRegex.Split(path);
		var queue = new Queue<string>(split);
		if (queue.Count == 0)
			return default!;

		var d = new DynamicValue(_backingDictionary);
		while (queue.Count > 0)
		{
			var key = queue.Dequeue().Replace(@"\.", ".");
			d = ResolvePathSegment(d, key, queue.Count == 0);
		}

		// A JsonResponse reads any scalar as a string, as its JSON text, so a DynamicResponse does too.
		if (typeof(T) == typeof(string) && d.TryParse<string>() is null && ScalarText(d) is { } text)
			return (T)(object)text;

		// ... and an int from a string that holds one, as a JsonResponse does
		if (typeof(T) == typeof(int) && d.TryParse<int>() == 0 && StringValue(d) is { } digits && int.TryParse(digits, out var parsed))
			return (T)(object)parsed;

		return d.TryParse<T>()!;
	}

	private static string? StringValue(DynamicValue d) => d.Value switch
	{
		JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
		string s => s,
		_ => null
	};

	private static string? ScalarText(DynamicValue d) => d.Value switch
	{
		JsonElement { ValueKind: JsonValueKind.True } => "true",
		JsonElement { ValueKind: JsonValueKind.False } => "false",
		JsonElement { ValueKind: JsonValueKind.Number } e => e.GetRawText(),
		bool b => b ? "true" : "false",
		IFormattable f and (sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal) =>
			f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
		_ => null
	};

	// Positions (_first_, _last_, [N]) are for arrays, as they are on a JsonResponse. An object is looked up by its keys.
	private static bool IsArray(DynamicValue d) => d.Value switch
	{
		JsonElement e => e.ValueKind == JsonValueKind.Array,
		string => false,
		IDictionary<string, object> => false,
		IDictionary<string, DynamicValue> => false,
		System.Collections.IEnumerable => true,
		_ => false
	};

	internal static DynamicValue ResolvePathSegment(DynamicValue d, string key, bool isLast)
	{
		if (key == "_arbitrary_key_")
		{
			var dict = d?.ToDictionary();
			if (dict == null || dict.Count == 0)
				return DynamicValue.NullValue;

			var firstKey = dict.Keys.First();
			if (isLast)
				return new DynamicValue(firstKey);
			return dict[firstKey];
		}

		if (key == "_first_" || key == "[first()]")
			return IsArray(d) ? d[0] : DynamicValue.NullValue;

		if (key == "_last_" || key == "[last()]")
		{
			var count = d.Count;
			return IsArray(d) && count > 0 ? d[count - 1] : DynamicValue.NullValue;
		}

		// Bracket index: [N]
#if NETSTANDARD2_0 || NET462
		if (key.Length > 2 && key[0] == '[' && key[key.Length - 1] == ']' && int.TryParse(key.Substring(1, key.Length - 2), out var bracketIndex))
#else
		if (key.Length > 2 && key[0] == '[' && key[key.Length - 1] == ']' && int.TryParse(key.AsSpan(1, key.Length - 2), out var bracketIndex))
#endif
			return IsArray(d) && bracketIndex >= 0 ? d[bracketIndex] : DynamicValue.NullValue;

		// Plain numeric index: a position in an array, a key like any other on an object
		if (int.TryParse(key, out var i))
			return IsArray(d) ? (i >= 0 ? d[i] : DynamicValue.NullValue) : d[key];

		// A key is for an object. (Member access on a dynamic value, d.name, still projects a key over the elements of an array.)
		return IsArray(d) ? DynamicValue.NullValue : d[key];
	}

	/// <summary>
	/// Gets or sets the <see cref="DynamicValue" /> with the specified name.
	/// </summary>
	/// <value>A <see cref="DynamicValue" /> instance containing a value.</value>
	public DynamicValue this[string name]
	{
		get
		{
			name = GetNeutralKey(name);

			if (!_backingDictionary.TryGetValue(name, out var member))
			{
				member = new DynamicValue(null);
			}

			return member;
		}
		set
		{
			name = GetNeutralKey(name);

			_backingDictionary[name] = value ?? DynamicValue.NullValue;
		}
	}

	/// <summary>
	/// Gets an <see cref="ICollection{T}" /> containing the keys of the <see cref="DynamicDictionary" />.
	/// </summary>
	/// <returns>An <see cref="ICollection{T}" /> containing the keys of the <see cref="DynamicDictionary" />.</returns>
	public ICollection<string> Keys => _backingDictionary.Keys;

	/// <summary>
	/// Gets an <see cref="ICollection{T}" /> containing the values in the <see cref="DynamicDictionary" />.
	/// </summary>
	/// <returns>An <see cref="ICollection{T}" /> containing the values in the <see cref="DynamicDictionary" />.</returns>
	public ICollection<DynamicValue> Values => _backingDictionary.Values;

	/// <summary>
	/// Adds an item to the <see cref="DynamicDictionary" />.
	/// </summary>
	/// <param name="item">The object to add to the <see cref="DynamicDictionary" />.</param>
	public void Add(KeyValuePair<string, DynamicValue> item) => this[item.Key] = item.Value;

	/// <summary>
	/// Removes all items from the <see cref="DynamicDictionary" />.
	/// </summary>
	public void Clear() => _backingDictionary.Clear();

	/// <summary>
	/// Determines whether the <see cref="DynamicDictionary" /> contains a specific value.
	/// </summary>
	/// <returns>
	/// <see langword="true" /> if <paramref name="item" /> is found in the <see cref="DynamicDictionary" />; otherwise, <see langword="false" />.
	/// </returns>
	/// <param name="item">The object to locate in the <see cref="DynamicDictionary" />.</param>
	public bool Contains(KeyValuePair<string, DynamicValue> item) => _backingDictionary.Contains(item);

	/// <summary>
	/// Copies the elements of the <see cref="DynamicDictionary" /> to an <see cref="System.Array" />, starting at a particular
	/// <see cref="System.Array" /> index.
	/// </summary>
	/// <param name="array">
	/// The one-dimensional <see cref="System.Array" /> that is the destination of the elements copied from the
	/// <see cref="DynamicDictionary" />. The <see cref="System.Array" /> must have zero-based indexing.
	/// </param>
	/// <param name="arrayIndex">The zero-based index in <paramref name="array" /> at which copying begins.</param>
	public void CopyTo(KeyValuePair<string, DynamicValue>[] array, int arrayIndex) => _backingDictionary.CopyTo(array, arrayIndex);

	/// <summary>
	/// Removes the first occurrence of a specific object from the <see cref="DynamicDictionary" />.
	/// </summary>
	/// <returns>
	/// <see langword="true" /> if <paramref name="item" /> was successfully removed from the <see cref="DynamicDictionary" />; otherwise,
	/// <see langword="false" />.
	/// </returns>
	/// <param name="item">The object to remove from the <see cref="DynamicDictionary" />.</param>
	public bool Remove(KeyValuePair<string, DynamicValue> item) => _backingDictionary.Remove(item);

	/// <summary>
	/// Adds an element with the provided key and value to the <see cref="DynamicDictionary" />.
	/// </summary>
	/// <param name="key">The object to use as the key of the element to add.</param>
	/// <param name="value">The object to use as the value of the element to add.</param>
	public void Add(string key, DynamicValue value) => this[key] = value;

	/// <summary>
	/// Determines whether the <see cref="DynamicDictionary" /> contains an element with the specified key.
	/// </summary>
	/// <returns>
	/// <see langword="true" /> if the <see cref="DynamicDictionary" /> contains an element with the key; otherwise, <see langword="false" />.
	/// </returns>
	/// <param name="key">The key to locate in the <see cref="DynamicDictionary" />.</param>
	public bool ContainsKey(string key) => _backingDictionary.ContainsKey(key);

	/// <summary>
	/// Removes the element with the specified key from the <see cref="DynamicDictionary" />.
	/// </summary>
	/// <returns><see langword="true" /> if the element is successfully removed; otherwise, <see langword="false" />.</returns>
	/// <param name="key">The key of the element to remove.</param>
	public bool Remove(string key)
	{
		key = GetNeutralKey(key);
		return _backingDictionary.Remove(key);
	}

	/// <summary>
	/// Gets the value associated with the specified key.
	/// </summary>
	/// <returns>
	/// <see langword="true" /> if the <see cref="DynamicDictionary" /> contains an element with the specified key; otherwise,
	/// <see langword="false" />.
	/// </returns>
	/// <param name="key">The key whose value to get.</param>
	/// <param name="value">
	/// When this method returns, the value associated with the specified key, if the key is found; otherwise, the default
	/// value for the type of the <paramref name="value" /> parameter. This parameter is passed uninitialized.
	/// </param>
	public bool TryGetValue(string key, out DynamicValue value)
	{
		if (_backingDictionary.TryGetValue(key, out var foundValue))
		{
			value = foundValue;
			return true;
		}

		value = DynamicValue.NullValue;
		return false;
	}

	/// <summary>
	/// Returns the enumeration of all dynamic member names.
	/// </summary>
	/// <returns>A <see cref="IEnumerator" /> that contains dynamic member names.</returns>
	IEnumerator IEnumerable.GetEnumerator() => _backingDictionary.GetEnumerator();

	/// <summary>
	/// Returns an enumerator that iterates through the collection.
	/// </summary>
	/// <returns>A <see cref="IEnumerator{T}" /> that can be used to iterate through the collection.</returns>
	IEnumerator<KeyValuePair<string, DynamicValue>> IEnumerable<KeyValuePair<string, DynamicValue>>.GetEnumerator() => _backingDictionary.GetEnumerator();

	/// <summary>
	/// Indicates whether the current <see cref="DynamicDictionary" /> is equal to another object of the same type.
	/// </summary>
	/// <returns>
	/// <see langword="true" /> if the current instance is equal to the <paramref name="other" /> parameter; otherwise,
	/// <see langword="false" />.
	/// </returns>
	/// <param name="other">An <see cref="DynamicDictionary" /> instance to compare with this instance.</param>
	public bool Equals(DynamicDictionary? other)
	{
		if (ReferenceEquals(null, other))
		{
			return false;
		}

		return ReferenceEquals(this, other) || Equals(other._backingDictionary, _backingDictionary);
	}

	/// <summary>
	/// Creates a dynamic dictionary from an <see cref="IDictionary{TKey,TValue}" /> instance.
	/// </summary>
	/// <param name="values">An <see cref="IDictionary{TKey,TValue}" /> instance, that the dynamic dictionary should be created from.</param>
	/// <returns>An <see cref="DynamicDictionary" /> instance.</returns>
	public static DynamicDictionary Create(IDictionary<string, object?> values)
	{
		var instance = new DynamicDictionary();

		foreach (var key in values.Keys)
		{
			var v = values[key];
			instance[key] = v is DynamicValue av ? av : new DynamicValue(v);
		}

		return instance;
	}

	/// <summary>
	/// Creates a dynamic dictionary from an <see cref="JsonElement" /> instance.
	/// </summary>
	public static DynamicDictionary Create(JsonElement e)
	{
		var dict = e.ToDictionary();
		return dict == null ? Empty : Create(dict);
	}

	/// <summary>
	/// Provides the implementation for operations that set member values. Classes derived from the <see cref="System.Dynamic.DynamicObject" />
	/// class can override this method to specify dynamic behavior for operations such as setting a value for a property.
	/// </summary>
	/// <returns>
	/// true if the operation is successful; otherwise, false. If this method returns false, the run-time binder of the language
	/// determines the behavior. (In most cases, a language-specific run-time exception is thrown.)
	/// </returns>
	/// <param name="binder">
	/// Provides information about the object that called the dynamic operation. The binder.Name property provides the name of
	/// the member to which the value is being assigned. For example, for the statement sampleObject.SampleProperty = "Test", where sampleObject is
	/// an instance of the class derived from the <see cref="System.Dynamic.DynamicObject" /> class, binder.Name returns "SampleProperty". The
	/// binder.IgnoreCase property specifies whether the member name is case-sensitive.
	/// </param>
	/// <param name="value">
	/// The value to set to the member. For example, for sampleObject.SampleProperty = "Test", where sampleObject is an
	/// instance of the class derived from the <see cref="System.Dynamic.DynamicObject" /> class, the <paramref name="value" /> is "Test".
	/// </param>
	public override bool TrySetMember(SetMemberBinder binder, object? value)
	{
		this[binder.Name] = new DynamicValue(value);
		return true;
	}

	/// <summary>
	/// Provides the implementation for operations that get member values. Classes derived from the <see cref="System.Dynamic.DynamicObject" />
	/// class can override this method to specify dynamic behavior for operations such as getting a value for a property.
	/// </summary>
	/// <returns>
	/// true if the operation is successful; otherwise, false. If this method returns false, the run-time binder of the language
	/// determines the behavior. (In most cases, a run-time exception is thrown.)
	/// </returns>
	/// <param name="binder">
	/// Provides information about the object that called the dynamic operation. The binder.Name property provides the name of
	/// the member on which the dynamic operation is performed. For example, for the Console.WriteLine(sampleObject.SampleProperty) statement,
	/// where sampleObject is an instance of the class derived from the <see cref="System.Dynamic.DynamicObject" /> class, binder.Name returns
	/// "SampleProperty". The binder.IgnoreCase property specifies whether the member name is case-sensitive.
	/// </param>
	/// <param name="result">
	/// The result of the get operation. For example, if the method is called for a property, you can assign the property
	/// value to <paramref name="result" />.
	/// </param>
	public override bool TryGetMember(GetMemberBinder binder, out object result)
	{
		if (!_backingDictionary.TryGetValue(binder.Name, out var v))
		{
			result = new DynamicValue(null);
		}
		else
			result = v;

		return true;
	}

	/// <summary>
	/// Returns the enumeration of all dynamic member names.
	/// </summary>
	/// <returns>A <see cref="IEnumerable{T}" /> that contains dynamic member names.</returns>
	public override IEnumerable<string> GetDynamicMemberNames() => _backingDictionary.Keys;

	/// <summary>
	/// Determines whether the specified <see cref="object" /> is equal to this instance.
	/// </summary>
	/// <param name="obj">The <see cref="object" /> to compare with this instance.</param>
	/// <returns>
	/// <see langword="true" /> if the specified <see cref="object" /> is equal to this instance; otherwise,
	/// <see langword="false" />.
	/// </returns>
	public override bool Equals(object? obj)
	{
		if (ReferenceEquals(null, obj))
		{
			return false;
		}

		if (ReferenceEquals(this, obj))
		{
			return true;
		}

		return obj.GetType() == typeof(DynamicDictionary) && Equals((DynamicDictionary)obj);
	}

	/// <summary>
	/// Returns a hash code for this <see cref="DynamicDictionary" />.
	/// </summary>
	/// <returns> A hash code for this <see cref="DynamicDictionary" />, suitable for use in hashing algorithms and data structures like a hash table.</returns>
	public override int GetHashCode() => _backingDictionary?.GetHashCode() ?? 0;

	private static string GetNeutralKey(string key) => key;
}
