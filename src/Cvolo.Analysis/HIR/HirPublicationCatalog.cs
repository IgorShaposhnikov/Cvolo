using System.Collections.Immutable;
using Cvolo.Analysis.Symbols.Base;
using Cvolo.Core.AST.Base;
using Cvolo.Core.AST.Expressions;

namespace Cvolo.Analysis.HIR;

/// <summary>
/// Exact identity under which a body product is published. Callable,
/// environment and revision must all match before a publication can be
/// resolved; syntax nodes are lookup keys only, never identity authority.
/// </summary>
internal sealed record HirPublicationIdentity(TypeIdentity Callable, HirEnvironmentId Environment, HirBodyRevision Revision);

/// <summary>
/// One published body paired with the immutable compatibility view derived
/// from its frozen operations. Compatibility maps cannot become a second
/// mutable source of semantic truth.
/// </summary>
internal sealed record HirPublishedBody(HirPublicationIdentity Identity, ScalarHirBuilder.Publication Publication)
{
	internal HirBody Body => Publication.Body;
}

/// <summary>
/// Projected call index entry. Resolving a call always maps the identity back
/// to the exact frozen body and returns the operation from that body.
/// </summary>
internal sealed record HirPublishedCall(HirPublicationIdentity Publication, HirOperationId Operation);

/// <summary>
/// Immutable snapshot of published concrete HIR bodies and their projected
/// call/compatibility views. Replacement creates a new catalog instance;
/// no dictionary in the binding context is mutable publication authority.
/// </summary>
internal sealed class HirPublicationCatalog
{
	internal static HirPublicationCatalog Empty { get; } = new(
		ImmutableDictionary.Create<SyntaxNode, HirPublishedBody>(ReferenceEqualityComparer.Instance),
		ImmutableDictionary.Create<HirPublicationIdentity, HirPublishedBody>(),
		ImmutableDictionary.Create<CallExpressionSyntax, HirPublishedCall>(ReferenceEqualityComparer.Instance));

	private readonly ImmutableDictionary<SyntaxNode, HirPublishedBody> _bodies;
	private readonly ImmutableDictionary<HirPublicationIdentity, HirPublishedBody> _byIdentity;
	private readonly ImmutableDictionary<CallExpressionSyntax, HirPublishedCall> _calls;

	private HirPublicationCatalog(ImmutableDictionary<SyntaxNode, HirPublishedBody> bodies,
		ImmutableDictionary<HirPublicationIdentity, HirPublishedBody> byIdentity,
		ImmutableDictionary<CallExpressionSyntax, HirPublishedCall> calls)
	{
		_bodies = bodies;
		_byIdentity = byIdentity;
		_calls = calls;
	}

	internal IEnumerable<SyntaxNode> Declarations => _bodies.Keys;

	internal IEnumerable<HirPublishedBody> PublishedBodies => _byIdentity.Values;

	internal bool Contains(SyntaxNode declaration)
	{
		return _bodies.ContainsKey(declaration);
	}

	internal bool TryGetValue(SyntaxNode declaration, out ScalarHirBuilder.Publication publication)
	{
		return TryGet(declaration, out publication);
	}

	internal bool TryGet(SyntaxNode declaration, out ScalarHirBuilder.Publication publication)
	{
		if (_bodies.TryGetValue(declaration, out var published))
		{
			publication = published.Publication;
			return true;
		}

		publication = null!;
		return false;
	}

	internal bool TryGetPublished(SyntaxNode declaration, out HirPublishedBody published)
	{
		return _bodies.TryGetValue(declaration, out published!);
	}

	internal bool TryGetIdentity(HirPublicationIdentity identity, out HirPublishedBody published)
	{
		return _byIdentity.TryGetValue(identity, out published!);
	}

	internal ScalarHirBuilder.Publication? GetValueOrDefault(SyntaxNode declaration)
	{
		return _bodies.TryGetValue(declaration, out var published) ? published.Publication : null;
	}

	internal CallExpressionSyntax? FindCallSyntax(HirOperationId operationId)
	{
		foreach (var pair in _calls)
		{
			if (pair.Value.Operation == operationId)
				return pair.Key;
		}

		return null;
	}

	internal HirCall? GetCall(CallExpressionSyntax call)
	{
		if (!_calls.TryGetValue(call, out var reference)
			|| !_byIdentity.TryGetValue(reference.Publication, out var published))
			return null;

		return published.Body.GetOperation(reference.Operation) as HirCall;
	}

	internal HirPublicationCatalog PublishTree(SyntaxNode declaration, ScalarHirBuilder.Publication publication)
	{
		var catalog = PublishOne(declaration, publication);
		foreach (var nested in publication.NestedBodies)
		{
			catalog = catalog.PublishTree(nested.Key, nested.Value);
		}

		return catalog;
	}

	internal HirPublicationCatalog RemoveTree(SyntaxNode declaration, out bool removed)
	{
		if (!_bodies.TryGetValue(declaration, out var published))
		{
			removed = false;
			return this;
		}

		removed = true;
		var catalog = RemoveOne(declaration, published);
		foreach (var lambda in published.Publication.NestedBodies.Keys)
		{
			catalog = catalog.RemoveTree(lambda, out _);
		}

		return catalog;
	}

	private HirPublicationCatalog PublishOne(SyntaxNode declaration, ScalarHirBuilder.Publication publication)
	{
		var body = publication.Body;
		if (body.EnvironmentId is not { } environment || body.Status != HirBodyStatus.ValidConcrete)
			throw new InvalidOperationException("Published concrete HIR requires an immutable environment identity.");

		var identity = new HirPublicationIdentity(body.Signature.Callable, environment, body.Revision);
		if (_bodies.ContainsKey(declaration) || _byIdentity.ContainsKey(identity))
			throw new InvalidOperationException("A HIR body publication already exists for this declaration or exact identity.");

		var published = new HirPublishedBody(identity, publication);
		var bodies = _bodies.Add(declaration, published);
		var byIdentity = _byIdentity.Add(identity, published);
		var calls = _calls;
		foreach (var pair in publication.Calls)
		{
			if (calls.ContainsKey(pair.Key))
				throw new InvalidOperationException("A HIR call compatibility projection already exists for this syntax site.");

			calls = calls.Add(pair.Key, new HirPublishedCall(identity, pair.Value));
		}

		return new HirPublicationCatalog(bodies, byIdentity, calls);
	}

	private HirPublicationCatalog RemoveOne(SyntaxNode declaration, HirPublishedBody published)
	{
		var bodies = _bodies.Remove(declaration);
		var byIdentity = _byIdentity.Remove(published.Identity);
		var calls = _calls;
		foreach (var call in published.Publication.Calls.Keys)
		{
			calls = calls.Remove(call);
		}

		return new HirPublicationCatalog(bodies, byIdentity, calls);
	}
}
