namespace DeadCellsMultiplayerMod;

/// <summary>
/// One authoritative identity for packaging, log diagnostics, and the network handshake.
/// Bump <see cref="NetworkProtocolVersion"/> whenever peers would interpret a packet differently.
/// </summary>
internal static class BuildInfo
{
    // Twin Cells (M0b): the identity comes from TwinCells.Identity.Product (project plan section 3). The build field is
    // "TwinCells-<version>"; the exact build match of the handshake stays until M6.
    public const string Version = TwinCells.Identity.Product.Build;
    public const string SourceMarker = TwinCells.Identity.Product.SourceMarker;
    // Protocol 19: launch convergence, level-boundary identity, sequenced level seeds and ordered player positions.
    //   * The host re-publishes the full launch prerequisite set (GEN/CGDATA/RUNCOMMIT/SEED/
    //     RUNEXEC) until the client confirms, and GEN is host-cached and replayed to late joiners.
    //     A protocol 17 peer never sends or expects that repetition.
    //   * RUNREADY is now actually emitted, so the session phase reaches Playing and the save guard
    //     disarms. A peer that never sends it would leave the other side's launch unconfirmed.
    //   * EXITREADY carries the reporting peer's level id; a protocol 17 peer omits it and its
    //     readiness would be accepted for the wrong level.
    //   * EXITCOMMIT: the host now AUTHORS level transitions (sequence + door + destination). A
    //     peer that neither sends nor waits for it would transition on its own timing.
    //   * SPAWNANCHOR: host-approved safe spawn for mid-run joiners.
    //   * Boss snapshots may carry Conjunctivius vulnerability/arena-platform fields; a peer
    //     without them computes vulnerability locally and can disagree with the host.
    //   * LSEED now carries a monotonic generation sequence (level|seq|seed), preventing a delayed
    //     seed from a previous visit/restart from being consumed by a new generation of the same
    //     level id. Protocol 18 interpreted the second field as the seed itself.
    //   * Position snapshots carry the sender level id plus a monotonic sequence, so a delayed
    //     unreliable Steam packet from the previous passage cannot overwrite new-world coordinates.
    // These change how peers interpret the same exchange, so cross-version pairing is rejected.
    // Twin Cells protocol 100 = the 0.5.1 protocol 19 wire format under a new number, deliberately far from 19, so
    // 0.5.1 and Alpha2 peers refuse us on the protocol number (project plan sections 5.6 and 6).
    // Protocol 101 adds connection-scoped restart generations and tagged PrisonStart authority.
    public const int NetworkProtocolVersion = TwinCells.Identity.Product.Protocol;
}
