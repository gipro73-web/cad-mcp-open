# BIMwright rvt-mcp — third-party notice

- Upstream: <https://github.com/bimwright/rvt-mcp>, release v2.5.2, commit `8d7a27e4c9cecdcccf27a7be9ccb6e942b222c2c`.
- License: Apache License 2.0, copy of the upstream `LICENSE` at that commit in [`LICENSE`](LICENSE) (upstream git blob `9db8701179dfb8b92d9e67850cf26be39df754eb`). The upstream repository has no `NOTICE` file at that commit.
- Copyright notice of the upstream LICENSE: "Copyright 2026 Khoa Le".

## What cad-mcp-core uses

| cad-mcp-core file | Relation to upstream | Changes (Apache-2.0 §4(b)) |
|---|---|---|
| `src/CadMcp.RevitHost/Security/DocumentTargetGuard.cs` | **Adapted source** of `src/shared/Infrastructure/Execution/DocumentTargetGuard.cs` | namespace; System.Text.Json output; persistent fingerprint (CreationGUID + normalised path) added for idempotency binding |
| `src/CadMcp.RevitHost/Runtime/HostRuntime.cs` | design only (one ExternalEvent, FIFO queue, one command per Execute, re-raise while work remains) after `McpEventHandler`; no code copied | own implementation |
| `src/CadMcp.RevitHost/Operations/Rebar/RebarOps.cs` (`model.create_rebar_set`) | Revit API call pattern (`Rebar.CreateFromCurves` argument order) observed in `CreateRebarSetHandler`; no code copied | own implementation |

No BIMwright binaries, add-ins or packages are redistributed; the BIMwright add-in is not installed by cad-mcp-core.
