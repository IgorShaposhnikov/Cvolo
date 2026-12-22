using System.Collections.Immutable;
using Cvolo.Analysis.HIR;

namespace Cvolo.Analysis.MIR;

internal sealed record MirObligationId(MirGraphRevision Revision, HirRegionId Scope, int Ordinal);

internal sealed record MirObligationEntry(MirObligationId Id, HirRegionId Scope, HirLocalId? Owner,
	MirObligationKind Kind, MirProgramPoint? Registration, MirProgramPoint? Discharge, HirOrigin Origin);

/// <summary>
/// Explicit symbolic obligations of one graph revision: cleanup
/// activations and owned local discharges. An absent entry never implies
/// that an obligation was discharged.
/// </summary>
internal sealed record MirObligationTable(ImmutableArray<MirObligationEntry> Entries)
{
	internal static MirObligationTable Create(MirBody body)
	{
		var entries = ImmutableArray.CreateBuilder<MirObligationEntry>();
		foreach (var scope in body.Scopes.OrderBy(scope => scope.Id.Ordinal))
		{
			var ordinal = 0;
			foreach (var action in body.CleanupActions.Where(action => action.Scope == scope.Id))
			{
				var id = new MirObligationId(body.Revision, scope.Id, ordinal++);
				entries.Add(new MirObligationEntry(id, scope.Id, null, MirObligationKind.CleanupActivation,
					MirProgramPoint.ForEdge(new MirEdgeId(body.Revision, action.Entry, 0)), null, action.Origin));
			}

			foreach (var owner in scope.OwnedCleanup)
			{
				var id = new MirObligationId(body.Revision, scope.Id, ordinal++);
				var local = body.Locals[owner.Ordinal];
				entries.Add(new MirObligationEntry(id, scope.Id, owner, MirObligationKind.OwnershipDestruction,
					null, null, local.Origin));
			}
		}

		return new MirObligationTable(entries.ToImmutable());
	}

	internal bool IsCompleteFor(MirBody body)
	{
		if (Entries.IsDefault)
			return false;

		var expected = Create(body).Entries.Length;
		return Entries.Length == expected
			&& Entries.All(entry => entry.Id.Revision == body.Revision && entry.Id.Ordinal >= 0);
	}
}
