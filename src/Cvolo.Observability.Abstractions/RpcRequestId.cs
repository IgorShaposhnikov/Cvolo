using System.Globalization;

namespace Cvolo.Observability.Abstractions;

/// <summary>
/// Typed JSON-RPC request id preserved across the protocol boundary (§5, §21.1).
/// Numeric and string ids must never be merged into one representation:
/// <c>{"type":"number","value":42}</c> stays distinct from <c>{"type":"string","value":"42"}</c>.
/// </summary>
public readonly record struct RpcRequestId
{
	/// <summary>
	/// "number" or "string" — the JSON type of the protocol id.
	/// </summary>
	public string Type { get; }

	/// <summary>
	/// Textual value; numeric ids keep invariant culture form and are re-emitted as JSON numbers.
	/// </summary>
	public string Value { get; }

	/// <summary>
	/// Initializes a request identifier with its JSON type and textual value.
	/// </summary>
	private RpcRequestId(string type, string value)
	{
		Type = type;
		Value = value;
	}

	/// <summary>
	/// Indicates whether the protocol id was a JSON number.
	/// </summary>
	public bool IsNumber => Type == "number";

	/// <summary>
	/// Creates a numeric request identifier from an integer value using invariant culture.
	/// </summary>
	public static RpcRequestId Number(long value)
	{
		return new RpcRequestId("number", value.ToString(CultureInfo.InvariantCulture));
	}

	/// <summary>
	/// Creates a numeric request identifier from an already formatted raw value.
	/// </summary>
	public static RpcRequestId Number(string rawValue)
	{
		return new RpcRequestId("number", rawValue);
	}

	/// <summary>
	/// Creates a textual request identifier.
	/// </summary>
	public static RpcRequestId Text(string value)
	{
		return new RpcRequestId("string", value);
	}

	/// <summary>
	/// Formats the request identifier as its type and value pair.
	/// </summary>
	public override string ToString()
	{
		return $"{Type}:{Value}";
	}
}
