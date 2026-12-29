using Cvolo.Observability.Abstractions;

namespace Cvolo.Observability;

/// <summary>
/// Defense in depth for the metadata-only recording modes. Sanitization
/// precedes queue insertion, so neither an in-memory collector nor the JSONL
/// writer can recover the omitted payload from a StampedEvent.
///
/// Reason and string RPC IDs are sanitized as well as attributes. Full
/// source consent/revoke and envelope-wide field policies remain outstanding.
/// </summary>
internal static class EventPrivacyFilter
{
	private const int MaxKeyLength = 96;
	private const int MaxValueLength = 256;

	/// <summary>
	/// Materializes an immutable snapshot: caller-owned lists cannot be mutated
	/// after Emit to smuggle raw content into the async writer.
	/// </summary>
	internal static CompilerEvent Project(in CompilerEvent value)
	{
		var attributes = value.Attributes;
		var safeReason = SafeMachineReason(value.Reason);
		var safeRpcId = SafeRpcId(value.RpcRequestId);

		if (attributes is null || attributes.Count == 0)
			return value with { Reason = safeReason, RpcRequestId = safeRpcId };

		var sanitized = new List<KeyValuePair<string, string>>(attributes.Count + 1);
		var omitted = 0;

		foreach (var attribute in attributes)
		{
			if (IsSensitiveKey(attribute.Key) || IsSensitiveValue(attribute.Value))
			{
				omitted++;

				continue;
			}

			sanitized.Add(attribute);
		}

		if (omitted > 0)
		{
			sanitized.Add(new("redaction.omittedAttributeCount", omitted.ToString(System.Globalization.CultureInfo.InvariantCulture)));
		}

		return value with
		{
			Reason = safeReason,
			RpcRequestId = safeRpcId,
			Attributes = sanitized.ToArray(),
		};
	}

	/// <summary>
	/// Keeps only bounded machine reason codes, replacing paths, credentials, and
	/// free-form text with the redaction sentinel.
	/// </summary>
	private static string? SafeMachineReason(string? reason)
	{
		if (reason is null)
			return null;

		if (reason.Length is < 1 or > 96)
			return "redacted_evidence";

		if (IsSensitiveValue(reason))
			return "redacted_evidence";

		// Machine reason codes are not free-form exception messages.
		foreach (var ch in reason)
		{
			if (!IsAllowedMachineTokenCharacter(ch))
				return "redacted_evidence";
		}

		return reason;
	}

	/// <summary>
	/// Preserves numeric and safe string JSON-RPC ids while redacting unsafe string ids;
	/// numeric ids never enter the text-character policy.
	/// </summary>
	private static RpcRequestId? SafeRpcId(RpcRequestId? rpcRequestId)
	{
		if (rpcRequestId is not { IsNumber: false } textId)
			return rpcRequestId;

		// JSON-RPC allows arbitrary string request IDs. The generated
		// RequestUid remains the correlation identity even if the client's
		// original protocol ID has to be redacted.
		var raw = textId.Value;
		if (raw.Length is < 1 or > 96)
			return RpcRequestId.Text("[redacted]");

		if (IsSensitiveValue(raw))
			return RpcRequestId.Text("[redacted]");

		foreach (var ch in raw)
		{
			if (!IsAllowedMachineTokenCharacter(ch))
				return RpcRequestId.Text("[redacted]");
		}

		return rpcRequestId;
	}

	/// <summary>
	/// Exact attribute-name denylist for data-bearing fields.
	/// </summary>
	/// <remarks>
	/// Values are independently examined by IsSensitiveValue. Machine-coded fields like
	/// queryContext and tokenCount must remain observable.
	/// </remarks>
	private static readonly HashSet<string> _sensitiveAttributeNames =
		[
			with(StringComparer.OrdinalIgnoreCase),
			"source", "sourceText", "sourceCode", "rawSource", "rawText",
			"text", "content", "documentText", "documentContent",
			"fileContent", "symbolName", "symbolDisplayName", "displayName",
			"filePath", "fileUri", "documentUri", "workspaceUri",
			"workspacePath", "projectPath", "absolutePath", "homePath",
			"path", "uri", "stackTrace", "stack", "exception.message",
			"exception.stack", "password", "passwd", "secret", "secretKey",
			"token", "accessToken", "refreshToken", "authToken",
			"authorization", "cookie", "apiKey", "commandLine",
			"environment", "environmentVariables",
		];

	/// <summary>
	/// Dotted attribute-name suffixes denoting nested data-bearing fields.
	/// </summary>
	private static readonly string[] _sensitiveAttributeSuffixes =
	[
		".source", ".sourceText", ".sourceCode", ".rawText",
		".content", ".documentText", ".text", ".filePath",
		".fileUri", ".documentUri", ".path", ".uri",
		".exception.message", ".exception.stack", ".message",
		".stack", ".stackTrace", ".symbolName", ".displayName",
		".password", ".secret", ".token", ".accessToken",
		".refreshToken", ".authorization", ".cookie",
		".apiKey", ".commandLine", ".environment",
	];

	/// <summary>
	/// Ordered sensitive-value markers checked without allocation.
	/// </summary>
	private static readonly string[] _sensitiveValueMarkers =
	[
		"file://",
		"Bearer ",
		"-----BEGIN ",
		"ghp_",
		"github_pat_",
		"sk-",
	];

	/// <summary>
	/// Absolute filesystem prefixes treated as sensitive values.
	/// </summary>
	private static readonly string[] _absolutePathPrefixes =
	[
		"/home/",
		"/Users/",
		"/tmp/",
		"/root/",
		"/workspace/",
		"/mnt/",
	];

	/// <summary>
	/// Classifies attribute keys by identifier shape, exact denylist, and dotted suffix
	/// rules so arbitrary data-bearing names cannot enter the trace.
	/// </summary>
	private static bool IsSensitiveKey(string? key)
	{
		if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength)
			return true;

		// Key names are protocol identifiers, never arbitrary user text.
		foreach (var ch in key)
		{
			if (!IsAllowedKeyCharacter(ch))
				return true;
		}

		// Match semantic field names, not arbitrary substrings. For example,
		// queryContext and tokenCount are safe machine telemetry while
		// sourceText and accessToken are not. Substring matching broke
		// completion/classification observability.
		if (_sensitiveAttributeNames.Contains(key))
			return true;

		// Nested providers may prefix private fields (e.g. inner.exception.message
		// or transport.rawSource). Only segment boundaries may match, never
		// a fragment inside a machine counter name.
		foreach (var suffix in _sensitiveAttributeSuffixes)
		{
			if (key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Detects sensitive value shapes and rejects values that exceed the bounded metadata
	/// limit; decomposition keeps marker, absolute-path, and drive-path policies separate.
	/// </summary>
	private static bool IsSensitiveValue(string? value)
	{
		if (value is null || value.Length > MaxValueLength)
			return true;

		if (ContainsSensitiveMarker(value))
			return true;

		// Common absolute filesystem paths. Do not suppress legitimate LSP
		// machine methods such as "textDocument/definition".
		if (StartsWithAbsolutePathPrefix(value))
			return true;

		return ContainsWindowsDrivePath(value);
	}

	/// <summary>
	/// Tests a value against the ordered sensitive-marker policy list without allocating.
	/// </summary>
	private static bool ContainsSensitiveMarker(string value)
	{
		foreach (var marker in _sensitiveValueMarkers)
		{
			if (Contains(value, marker))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether a value begins with a known absolute filesystem root while leaving
	/// LSP machine methods such as textDocument/definition observable.
	/// </summary>
	private static bool StartsWithAbsolutePathPrefix(string value)
	{
		foreach (var prefix in _absolutePathPrefixes)
		{
			if (value.StartsWith(prefix, StringComparison.Ordinal))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Scans a value for a drive-qualified path prefix such as C:\ or D:/.
	/// </summary>
	private static bool ContainsWindowsDrivePath(string value)
	{
		for (var i = 0; i + 2 < value.Length; i++)
		{
			if (HasWindowsDrivePrefixAt(value, i))
				return true;
		}

		return false;
	}

	/// <summary>
	/// Checks whether an ASCII letter, colon, and slash form a drive path at the given
	/// index without reading past the validated window.
	/// </summary>
	private static bool HasWindowsDrivePrefixAt(string value, int index)
	{
		if (!IsAsciiLetter(value[index]))
			return false;

		if (value[index + 1] != ':')
			return false;

		return value[index + 2] is '\\' or '/';
	}

	/// <summary>
	/// Defines the bounded identifier character set permitted in machine reason codes
	/// and string RPC request ids.
	/// </summary>
	private static bool IsAllowedMachineTokenCharacter(char ch)
	{
		return IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or ':';
	}

	/// <summary>
	/// Defines the stricter identifier character set permitted in attribute keys, where
	/// colons are excluded.
	/// </summary>
	private static bool IsAllowedKeyCharacter(char ch)
	{
		return IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-';
	}

	/// <summary>
	/// Checks whether a character is an ASCII letter or decimal digit for machine-token
	/// validation.
	/// </summary>
	private static bool IsAsciiLetterOrDigit(char ch)
	{
		return IsAsciiLetter(ch) || ch is >= '0' and <= '9';
	}

	/// <summary>
	/// Checks whether a character is one of the ASCII letters a-z or A-Z.
	/// </summary>
	private static bool IsAsciiLetter(char ch)
	{
		return ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
	}

	/// <summary>
	/// Performs case-insensitive ordinal substring matching for the value-sensitivity
	/// policy.
	/// </summary>
	private static bool Contains(string text, string needle)
	{
		return text.Contains(needle, StringComparison.OrdinalIgnoreCase);
	}
}
