using System.Text.Json.Nodes;

namespace CadMcp.Engineering.Plans;

/// <summary>
/// Structured pad-footing input (examples/fm1_fok_input.json format) -> mcp_call plan (model part).
/// Exact port of <c>core/cadmcp/plans/kzh_pad_footing.py</c>.
/// </summary>
public static class KzhPadFooting
{
    public static readonly IReadOnlyDictionary<string, string> ClassAliases =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["A500C"] = "А500С",
        };

    public static readonly IReadOnlySet<string> SupportedRoles =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "base_mesh_xy",
            "pedestal_vertical",
            "pedestal_transverse_straight",
        };

    public static long ToWholeMm(double meters)
    {
        var v = Math.Round(meters * 1000.0, MidpointRounding.ToEven);
        if (Math.Abs(v - meters * 1000.0) > 1e-6)
            throw new PlanException($"elevation {JsonUtil.FormatGeneral(meters)} m is not a whole number of mm");
        return (long)v;
    }

    public static (string RebarClass, string Standard) ParseSteelClass(string steel)
    {
        var open = steel.IndexOf('(');
        var raw = (open >= 0 ? steel[..open] : steel).Trim();
        var cls = ClassAliases.TryGetValue(raw, out var mapped) ? mapped : raw;
        var std = "";
        if (open >= 0)
        {
            var close = steel.LastIndexOf(')');
            std = close > open ? steel[(open + 1)..close].Trim() : steel[(open + 1)..].Trim();
        }
        return (cls, std);
    }

    private static JsonObject? FindDecision(JsonObject? decisions, string id)
    {
        if (decisions?["decisions"] is not JsonArray arr)
            return null;
        foreach (var item in arr)
        {
            if (item is JsonObject d && string.Equals(JsonUtil.GetOptionalString(d, "id"), id, StringComparison.Ordinal))
                return d;
        }
        return null;
    }

    /// <summary>
    /// Computes bar sets (centerlines in mm, footing centre at x=y=0) and the explicit layout decisions relied upon.
    /// </summary>
    public static JsonObject Layout(JsonObject inp, JsonObject? decisions = null)
    {
        var c = JsonUtil.RequireObject(inp["concrete"], "concrete");
        var baseArr = JsonUtil.RequireArray(c["base_mm"], "concrete.base_mm");
        var bl = JsonUtil.RequireDouble(baseArr[0], "concrete.base_mm[0]");
        var bw = JsonUtil.RequireDouble(baseArr[1], "concrete.base_mm[1]");
        var bh = JsonUtil.RequireDouble(baseArr[2], "concrete.base_mm[2]");

        var pedArr = JsonUtil.RequireArray(c["pedestal_mm"], "concrete.pedestal_mm");
        var pl = JsonUtil.RequireDouble(pedArr[0], "concrete.pedestal_mm[0]");
        var pw = JsonUtil.RequireDouble(pedArr[1], "concrete.pedestal_mm[1]");
        var ph = JsonUtil.RequireDouble(pedArr[2], "concrete.pedestal_mm[2]");

        var el = JsonUtil.RequireObject(c["elevations_m"], "concrete.elevations_m");
        var zBot = ToWholeMm(JsonUtil.RequireDouble(el["bottom_base"], "concrete.elevations_m.bottom_base"));
        var zTb = ToWholeMm(JsonUtil.RequireDouble(el["top_base"], "concrete.elevations_m.top_base"));
        var zTp = ToWholeMm(JsonUtil.RequireDouble(el["top_pedestal"], "concrete.elevations_m.top_pedestal"));
        if (zTb - zBot != bh || zTp - zTb != ph)
            throw new PlanException("elevations are inconsistent with base/pedestal heights");

        var vol = (bl * bw * bh + pl * pw * ph) / 1e9;
        var inputVol = JsonUtil.RequireDouble(c["volume_m3"], "concrete.volume_m3");
        if (Math.Abs(vol - inputVol) > 0.005)
            throw new PlanException($"volume {JsonUtil.FormatGeneral(inputVol)} m3 does not match geometry {vol:F4} m3");

        var cov = JsonUtil.RequireObject(inp["covers_mm"], "covers_mm");
        var covBaseBottom = JsonUtil.RequireDouble(cov["base_bottom"], "covers_mm.base_bottom");
        var covBaseEdge = JsonUtil.RequireDouble(cov["base_edge_bar_offset"], "covers_mm.base_edge_bar_offset");
        var covPedSide = JsonUtil.RequireDouble(cov["pedestal_side"], "covers_mm.pedestal_side");

        var sets = new JsonArray();
        var used = new List<(string Id, string Status, JsonNode? Value)>();

        JsonNode? Use(string did, JsonNode defaultValue)
        {
            var found = FindDecision(decisions, did);
            string status;
            JsonNode? val;
            if (found is null)
            {
                status = "proposed";
                val = defaultValue;
            }
            else
            {
                status = JsonUtil.RequireString(found["status"], $"decisions.{did}.status");
                val = JsonUtil.DeepCloneNode(found["value"]);
            }
            used.Add((did, status, val));
            return val;
        }

        var reinforcement = JsonUtil.RequireArray(inp["reinforcement_approved_c230968"], "reinforcement_approved_c230968");
        foreach (var item in reinforcement)
        {
            var r = JsonUtil.RequireObject(item, "reinforcement_approved_c230968[]");
            var pos = JsonUtil.RequireString(r["pos"], "reinforcement.pos");
            var role = JsonUtil.RequireString(r["role"], "reinforcement.role");
            var d = JsonUtil.RequireDouble(r["diameter_mm"], "reinforcement.diameter_mm");
            var length = JsonUtil.RequireDouble(r["length_mm"], "reinforcement.length_mm");
            var n = JsonUtil.RequireInt64(r["qty"], "reinforcement.qty");

            if (!SupportedRoles.Contains(role))
                throw new PlanException($"role {role} is not supported by this plan");

            if (role == "base_mesh_xy")
            {
                var step = JsonUtil.RequireDouble(r["step_mm"], "reinforcement.step_mm");
                if (n % 2 != 0)
                    throw new PlanException("base_mesh_xy qty must split evenly into X and Y bars");
                var per = n / 2;
                var span = (per - 1) * step;
                if (Math.Abs(span - (bl - 2 * covBaseEdge)) > 0.5 || bl != bw)
                    throw new PlanException("mesh span does not match base size minus edge bar offsets");
                if (length > bl)
                    throw new PlanException("mesh bar longer than the base");

                var meshLayerObj = JsonUtil.RequireObject(Use("MESH-LAYER", new JsonObject { ["lower_layer_along"] = "x" }), "MESH-LAYER");
                var lower = JsonUtil.RequireString(meshLayerObj["lower_layer_along"], "MESH-LAYER.lower_layer_along");
                var z1 = zBot + covBaseBottom + d / 2.0;
                var (zx, zy) = lower == "x" ? (z1, z1 + d) : (z1 + d, z1);

                sets.Add(MakeSet(pos, role, d, length, $"r{pos}x",
                    new[] { -length / 2.0, span / 2.0, zx },
                    new[] { length / 2.0, span / 2.0, zx },
                    new[] { 0.0, -1.0, 0.0 }, per, step));
                sets.Add(MakeSet(pos, role, d, length, $"r{pos}y",
                    new[] { span / 2.0, -length / 2.0, zy },
                    new[] { span / 2.0, length / 2.0, zy },
                    new[] { -1.0, 0.0, 0.0 }, per, step));
            }
            else if (role == "pedestal_vertical")
            {
                var step = JsonUtil.RequireDouble(r["step_mm"], "reinforcement.step_mm");
                if (n % 2 != 0)
                    throw new PlanException("pedestal_vertical qty must split into two opposite faces");
                var per = n / 2;

                var rows = JsonUtil.RequireObject(Use("VERT-ROWS", new JsonObject
                {
                    ["rows_on_faces_normal_to"] = "y",
                    ["row_axis_offset_mm"] = JsonUtil.NumberNode(covPedSide),
                    ["per_row"] = per,
                    ["step_mm"] = JsonUtil.NumberNode(step),
                }), "VERT-ROWS");

                var rowOffset = JsonUtil.RequireDouble(rows["row_axis_offset_mm"], "VERT-ROWS.row_axis_offset_mm");
                var rowsPerRow = JsonUtil.RequireInt64(rows["per_row"], "VERT-ROWS.per_row");
                var rowsStep = JsonUtil.RequireDouble(rows["step_mm"], "VERT-ROWS.step_mm");
                var normalTo = JsonUtil.RequireString(rows["rows_on_faces_normal_to"], "VERT-ROWS.rows_on_faces_normal_to");

                var off = pl / 2.0 - rowOffset;
                if (rowsPerRow != per || rowsStep != step || Math.Abs((per - 1) * step - 2 * off) > 0.5 || pl != pw)
                    throw new PlanException("vertical bar rows do not match the pedestal size, offsets and input step");

                Use("VERT-ENDS", new JsonObject
                {
                    ["bottom_end"] = "base bottom + mesh clear cover",
                    ["top_gap_mm"] = null,
                });

                var z0 = zBot + covBaseBottom;
                if (zTp - (z0 + length) < 0)
                    throw new PlanException("vertical bars do not fit between bottom cover and pedestal top");

                foreach (var (sgn, tag) in new[] { (1.0, "a"), (-1.0, "b") })
                {
                    double[] st;
                    double[] dr;
                    if (normalTo == "x")
                    {
                        st = new[] { sgn * off, off, z0 };
                        dr = new[] { 0.0, -1.0, 0.0 };
                    }
                    else
                    {
                        st = new[] { off, sgn * off, z0 };
                        dr = new[] { -1.0, 0.0, 0.0 };
                    }
                    sets.Add(MakeSet(pos, role, d, length, $"r{pos}{tag}",
                        st, new[] { st[0], st[1], z0 + length }, dr, per, step));
                }
            }
            else if (role == "pedestal_transverse_straight")
            {
                if (n % 2 != 0)
                    throw new PlanException("pedestal_transverse_straight qty must split into two sets");
                var per = n / 2;
                if (length > Math.Max(pl, pw))
                    throw new PlanException("transverse bar longer than the pedestal");

                JsonObject? vert = null;
                foreach (var x in reinforcement)
                {
                    if (x is JsonObject xo && JsonUtil.GetOptionalString(xo, "role") == "pedestal_vertical")
                    {
                        vert = xo;
                        break;
                    }
                }
                if (vert is null)
                    throw new PlanException("pedestal_transverse_straight requires a pedestal_vertical entry");
                var vertStep = JsonUtil.RequireDouble(vert["step_mm"], "pedestal_vertical.step_mm");

                var defaultLevels = new JsonArray();
                for (var i = 0; i < per; i++)
                    defaultLevels.Add(JsonValue.Create(zTp - 100 - 400 * i));

                var tie = JsonUtil.RequireObject(Use("TIE-LAYOUT", new JsonObject
                {
                    ["along"] = "y",
                    ["in_vertical_rows"] = false,
                    ["x_mm"] = JsonValue.Create(pl / 2.0 - covPedSide - vertStep / 2.0),
                    ["levels_z_mm"] = defaultLevels,
                }), "TIE-LAYOUT");

                var levelsArr = JsonUtil.RequireArray(tie["levels_z_mm"], "TIE-LAYOUT.levels_z_mm");
                var levels = new List<double>(levelsArr.Count);
                foreach (var lv in levelsArr)
                    levels.Add(JsonUtil.RequireDouble(lv, "TIE-LAYOUT.levels_z_mm[]"));

                if (levels.Count != per || levels.Any(z => !(zTb < z && z < zTp)))
                    throw new PlanException("transverse bar levels must be inside the pedestal, one per bar of a set");

                var gaps = new HashSet<double>();
                for (var i = 0; i + 1 < levels.Count; i++)
                    gaps.Add(Math.Round(levels[i] - levels[i + 1], 6, MidpointRounding.ToEven));

                if (gaps.Count > 1)
                    throw new PlanException("transverse bar levels must be equally spaced (one native set per row)");
                var zstep = gaps.Count == 1 ? gaps.First() : 0.0;

                double xt;
                if (JsonUtil.GetOptionalBool(tie, "in_vertical_rows"))
                {
                    var rowsVal = FindDecision(decisions, "VERT-ROWS")?["value"] as JsonObject;
                    if (rowsVal is null)
                        throw new PlanException("TIE-LAYOUT in_vertical_rows needs the VERT-ROWS decision");
                    var off = pl / 2.0 - JsonUtil.RequireDouble(rowsVal["row_axis_offset_mm"], "VERT-ROWS.row_axis_offset_mm");
                    var axisOffset = JsonUtil.RequireDouble(tie["axis_offset_from_row_axis_mm"], "TIE-LAYOUT.axis_offset_from_row_axis_mm");
                    var side = JsonUtil.RequireString(tie["side"], "TIE-LAYOUT.side");
                    xt = off + axisOffset * (side == "inside" ? -1.0 : 1.0);
                }
                else
                {
                    xt = JsonUtil.RequireDouble(tie["x_mm"], "TIE-LAYOUT.x_mm");
                }

                var along = JsonUtil.RequireString(tie["along"], "TIE-LAYOUT.along");
                foreach (var (sgn, tag) in new[] { (1.0, "a"), (-1.0, "b") })
                {
                    double[] st;
                    double[] en;
                    if (along == "y")
                    {
                        st = new[] { sgn * xt, -length / 2.0, levels[0] };
                        en = new[] { sgn * xt, length / 2.0, levels[0] };
                    }
                    else
                    {
                        st = new[] { -length / 2.0, sgn * xt, levels[0] };
                        en = new[] { length / 2.0, sgn * xt, levels[0] };
                    }
                    sets.Add(MakeSet(pos, role, d, length, $"r{pos}{tag}",
                        st, en, new[] { 0.0, 0.0, -1.0 }, per, zstep));
                }
            }
        }

        var decisionsUsed = new JsonArray();
        var assumptions = new JsonArray();
        foreach (var (id, status, val) in used)
        {
            decisionsUsed.Add(new JsonObject
            {
                ["id"] = id,
                ["status"] = status,
                ["value"] = JsonUtil.DeepCloneNode(val),
            });
            if (status is not ("from_source" or "confirmed"))
            {
                assumptions.Add(new JsonObject
                {
                    ["id"] = id,
                    ["status"] = status,
                    ["text"] = JsonUtil.SerializePythonCompat(val, sortKeys: false),
                });
            }
        }

        return new JsonObject
        {
            ["z_bottom"] = zBot,
            ["z_top_base"] = zTb,
            ["z_top_pedestal"] = zTp,
            ["sets"] = sets,
            ["decisions_used"] = decisionsUsed,
            ["assumptions"] = assumptions,
        };
    }

    public static JsonObject Build(JsonObject inp, JsonObject profile, string runId, JsonObject? decisions = null)
    {
        var mark = JsonUtil.RequireString(inp["mark"], "mark");
        var c = JsonUtil.RequireObject(inp["concrete"], "concrete");
        var concClass = JsonUtil.RequireString(c["class"], "concrete.class");
        var roles = JsonUtil.RequireObject(profile["roles"], "roles");
        var role = JsonUtil.RequireObject(roles["isolated_footing_with_pedestal"], "roles.isolated_footing_with_pedestal");
        var tp = JsonUtil.RequireObject(role["type_parameters_mm"], "roles.isolated_footing_with_pedestal.type_parameters_mm");

        var concreteClasses = JsonUtil.RequireObject(profile["concrete_classes"], "concrete_classes");
        if (!concreteClasses.TryGetPropertyValue(concClass, out var concNode) || concNode is not JsonObject conc)
            throw new PlanException($"Concrete class {concClass} has no profile mapping (no substitution).");

        var lay = Layout(inp, decisions);
        var covers = JsonUtil.RequireObject(inp["covers_mm"], "covers_mm");
        var cBottom = JsonUtil.RequireDouble(covers["base_bottom"], "covers_mm.base_bottom");

        var unknowns = new JsonArray();
        if (string.Equals(JsonUtil.GetOptionalString(conc, "physical_properties"), "UNKNOWN", StringComparison.Ordinal))
        {
            unknowns.Add(new JsonObject
            {
                ["rule"] = "MAT-PHYS-001",
                ["what"] = $"physical properties of {concClass}",
            });
        }

        var classes = new SortedDictionary<string, SortedSet<double>>(StringComparer.Ordinal);
        var stds = new SortedSet<(string Cls, string Std)>(Comparer<(string Cls, string Std)>.Create((a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Cls, b.Cls);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Std, b.Std);
        }));

        var reinforcement = JsonUtil.RequireArray(inp["reinforcement_approved_c230968"], "reinforcement_approved_c230968");
        foreach (var item in reinforcement)
        {
            var r = JsonUtil.RequireObject(item, "reinforcement_approved_c230968[]");
            var (cls, std) = ParseSteelClass(JsonUtil.RequireString(r["steel_fok"], "reinforcement.steel_fok"));
            var d = JsonUtil.RequireDouble(r["diameter_mm"], "reinforcement.diameter_mm");
            if (!classes.TryGetValue(cls, out var ds))
            {
                ds = new SortedSet<double>();
                classes[cls] = ds;
            }
            ds.Add(d);
            stds.Add((cls, std));
        }

        var rebarClasses = JsonUtil.RequireObject(profile["rebar_classes"], "rebar_classes");
        foreach (var (cls, std) in stds)
        {
            if (rebarClasses[cls] is JsonObject rcObj)
            {
                var note = JsonUtil.GetOptionalString(rcObj, "standard_note");
                if (!string.IsNullOrEmpty(note) && !string.IsNullOrEmpty(std))
                {
                    unknowns.Add(new JsonObject
                    {
                        ["rule"] = "RB-STD-001",
                        ["what"] = $"{cls}: source standard '{std}'",
                        ["why"] = note,
                    });
                }
            }
        }

        unknowns.Add(new JsonObject
        {
            ["rule"] = "RB-PHYS-001",
            ["what"] = "physical steel properties of derived classes are not asserted",
        });
        unknowns.Add(new JsonObject
        {
            ["rule"] = "KEY-ROLE-001",
            ["what"] = "role -> key '1. Основная' needs engineer confirmation",
        });

        foreach (var uNode in JsonUtil.RequireArray(lay["decisions_used"], "layout.decisions_used"))
        {
            var u = JsonUtil.RequireObject(uNode, "layout.decisions_used[]");
            var status = JsonUtil.RequireString(u["status"], "decision.status");
            if (status is not ("from_source" or "confirmed"))
            {
                var id = JsonUtil.RequireString(u["id"], "decision.id");
                unknowns.Add(new JsonObject
                {
                    ["rule"] = "LAYOUT-" + id,
                    ["what"] = $"decision {id} is '{status}'",
                    ["value"] = JsonUtil.DeepCloneNode(u["value"]),
                });
            }
        }

        JsonObject WithKeys(string label, JsonObject args)
        {
            args["expected_document_id"] = "$DOC";
            args["idempotency_key"] = $"{runId}:{label}";
            return args;
        }

        var calls = new JsonArray();
        foreach (var (cls, ds) in classes)
        {
            foreach (var dc in AdskRebar.DerivationCalls(profile, cls, ds, runId))
                calls.Add(dc);
        }

        var zb = JsonUtil.RequireInt64(lay["z_bottom"], "layout.z_bottom");
        var level = KzhIsolatedFooting.FormatLevelName(mark, zb);
        var baseArr = JsonUtil.RequireArray(c["base_mm"], "concrete.base_mm");
        var bl = JsonUtil.RequireDouble(baseArr[0], "concrete.base_mm[0]");
        var bw = JsonUtil.RequireDouble(baseArr[1], "concrete.base_mm[1]");
        var bh = JsonUtil.RequireDouble(baseArr[2], "concrete.base_mm[2]");
        var pedArr = JsonUtil.RequireArray(c["pedestal_mm"], "concrete.pedestal_mm");
        var pl = JsonUtil.RequireDouble(pedArr[0], "concrete.pedestal_mm[0]");
        var pw = JsonUtil.RequireDouble(pedArr[1], "concrete.pedestal_mm[1]");
        var ph = JsonUtil.RequireDouble(pedArr[2], "concrete.pedestal_mm[2]");
        var half = bl / 2.0 + 500.0;

        var instanceMarks = new JsonObject();
        foreach (var mp in JsonUtil.RequireArray(role["instance_mark_parameters"], "role.instance_mark_parameters"))
            instanceMarks[JsonUtil.RequireString(mp, "instance_mark_parameters[]")] = new JsonObject { ["value"] = mark };

        calls.Add(new JsonObject
        {
            ["label"] = "level",
            ["tool"] = "revit_create_level",
            ["args"] = WithKeys("level", new JsonObject { ["name"] = level, ["elevation_mm"] = zb }),
        });
        calls.Add(new JsonObject
        {
            ["label"] = "grid_1",
            ["tool"] = "revit_create_grid",
            ["args"] = WithKeys("grid_1", new JsonObject
            {
                ["name"] = "1",
                ["start"] = new JsonObject { ["x"] = 0, ["y"] = JsonUtil.NumberNode(-half) },
                ["end"] = new JsonObject { ["x"] = 0, ["y"] = JsonUtil.NumberNode(half) },
            }),
        });
        calls.Add(new JsonObject
        {
            ["label"] = "grid_A",
            ["tool"] = "revit_create_grid",
            ["args"] = WithKeys("grid_A", new JsonObject
            {
                ["name"] = "А",
                ["start"] = new JsonObject { ["x"] = JsonUtil.NumberNode(-half), ["y"] = 0 },
                ["end"] = new JsonObject { ["x"] = JsonUtil.NumberNode(half), ["y"] = 0 },
            }),
        });
        calls.Add(new JsonObject
        {
            ["label"] = "type",
            ["tool"] = "revit_duplicate_family_type",
            ["args"] = WithKeys("type", new JsonObject
            {
                ["category"] = JsonUtil.RequireString(role["category"], "role.category"),
                ["source"] = new JsonObject
                {
                    ["family"] = JsonUtil.RequireString(role["family"], "role.family"),
                    ["type"] = JsonUtil.RequireString(role["source_type"], "role.source_type"),
                },
                ["new_type_name"] = mark,
                ["type_params"] = new JsonObject
                {
                    [JsonUtil.RequireString(tp["footing_length"], "tp.footing_length")] = new JsonObject { ["value"] = JsonUtil.NumberNode(bl), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["footing_width"], "tp.footing_width")] = new JsonObject { ["value"] = JsonUtil.NumberNode(bw), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["footing_height"], "tp.footing_height")] = new JsonObject { ["value"] = JsonUtil.NumberNode(bh), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["pedestal_length"], "tp.pedestal_length")] = new JsonObject { ["value"] = JsonUtil.NumberNode(pl), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["pedestal_width"], "tp.pedestal_width")] = new JsonObject { ["value"] = JsonUtil.NumberNode(pw), ["unit"] = "mm" },
                    [JsonUtil.RequireString(tp["pedestal_height"], "tp.pedestal_height")] = new JsonObject { ["value"] = JsonUtil.NumberNode(ph), ["unit"] = "mm" },
                },
            }),
        });
        calls.Add(new JsonObject
        {
            ["label"] = "material",
            ["tool"] = "revit_set_type_material",
            ["args"] = WithKeys("material", new JsonObject
            {
                ["type_id"] = "$type.result.type_id",
                ["parameter"] = "structural_material",
                ["material"] = new JsonObject { ["name"] = JsonUtil.RequireString(conc["material"], $"concrete_classes.{concClass}.material") },
            }),
        });
        calls.Add(new JsonObject
        {
            ["label"] = "footing",
            ["tool"] = "revit_place_isolated_foundation",
            ["args"] = WithKeys("footing", new JsonObject
            {
                ["type"] = new JsonObject
                {
                    ["family"] = JsonUtil.RequireString(role["family"], "role.family"),
                    ["type"] = mark,
                    ["type_id"] = "$type.result.type_id",
                },
                ["level"] = level,
                ["point"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["z"] = 0 },
                ["instance_params"] = instanceMarks,
            }),
        });

        var gaps = new JsonObject
        {
            ["design_input"] = new JsonObject { ["bottom_clear_mm"] = JsonUtil.NumberNode(cBottom) },
            ["top"] = "template default",
            ["other"] = "template default",
            ["planned_min_clear_mm"] = ComputeCoverGaps(inp, lay),
        };

        calls.Add(new JsonObject
        {
            ["label"] = "cover",
            ["tool"] = "revit_set_host_cover",
            ["args"] = WithKeys("cover", new JsonObject
            {
                ["host_id"] = "$footing.result.element_id",
                ["bottom"] = new JsonObject
                {
                    ["create"] = new JsonObject
                    {
                        ["name"] = $"QA {JsonUtil.FormatGeneral(cBottom)} мм",
                        ["distance_mm"] = JsonUtil.NumberNode(cBottom),
                    },
                },
            }),
        });

        foreach (var sNode in JsonUtil.RequireArray(lay["sets"], "layout.sets"))
        {
            var s = JsonUtil.RequireObject(sNode, "layout.sets[]");
            var pos = JsonUtil.RequireString(s["pos"], "set.pos");
            var label = JsonUtil.RequireString(s["label"], "set.label");
            var setRole = JsonUtil.RequireString(s["role"], "set.role");
            var d = JsonUtil.RequireDouble(s["d"], "set.d");

            JsonObject? sourceRow = null;
            foreach (var rNode in reinforcement)
            {
                if (rNode is JsonObject ro && string.Equals(JsonUtil.GetOptionalString(ro, "pos"), pos, StringComparison.Ordinal))
                {
                    sourceRow = ro;
                    break;
                }
            }
            if (sourceRow is null)
                throw new PlanException($"Reinforcement position '{pos}' not found in input.");

            var (cls, _) = ParseSteelClass(JsonUtil.RequireString(sourceRow["steel_fok"], "reinforcement.steel_fok"));
            var startArr = JsonUtil.RequireArray(s["start"], "set.start");
            var endArr = JsonUtil.RequireArray(s["end"], "set.end");
            var dirArr = JsonUtil.RequireArray(s["dir"], "set.dir");

            var args = WithKeys(label, new JsonObject
            {
                ["host_id"] = "$footing.result.element_id",
                ["bar_type"] = AdskRebar.BarTypeName(profile, cls, d),
                ["start"] = Point3(startArr),
                ["end"] = Point3(endArr),
                ["array_direction"] = Point3(dirArr),
                ["layout"] = new JsonObject
                {
                    ["rule"] = "fixed_number",
                    ["count"] = JsonUtil.RequireInt64(s["count"], "set.count"),
                    ["spacing_mm"] = JsonUtil.DeepCloneNode(s["step"]),
                },
                ["instance_params"] = AdskRebar.RebarInstanceParams(profile, setRole, pos),
            });

            var mat = AdskRebar.ExpectedMaterial(profile, cls);
            if (!string.IsNullOrEmpty(mat))
                args["expect_bar_material"] = mat;

            calls.Add(new JsonObject
            {
                ["label"] = label,
                ["tool"] = "revit_create_rebar_set",
                ["args"] = args,
            });
        }

        calls.Add(new JsonObject
        {
            ["label"] = "save",
            ["tool"] = "revit_save_document",
            ["args"] = WithKeys("save", new JsonObject()),
        });

        var aliasesUsed = new JsonObject();
        foreach (var (k2, v) in ClassAliases)
        {
            foreach (var rNode in reinforcement)
            {
                if (rNode is JsonObject ro &&
                    JsonUtil.GetOptionalString(ro, "steel_fok")?.StartsWith(k2, StringComparison.Ordinal) == true)
                {
                    aliasesUsed[k2] = v;
                    break;
                }
            }
        }

        return new JsonObject
        {
            ["schema"] = "cadmcp-operation-plan-v1",
            ["run_id"] = runId,
            ["input_sha256"] = JsonUtil.PythonCompatSha256(inp),
            ["profile_id"] = JsonUtil.RequireString(profile["profile_id"], "profile_id"),
            ["mark"] = mark,
            ["level"] = level,
            ["layout"] = lay,
            ["cover_parameters_mm"] = gaps,
            ["class_aliases"] = aliasesUsed,
            ["unknowns"] = unknowns,
            ["calls"] = calls,
        };
    }

    internal static JsonObject ComputeCoverGaps(JsonObject inp, JsonObject lay)
    {
        var c = JsonUtil.RequireObject(inp["concrete"], "concrete");
        var bl = JsonUtil.RequireDouble(JsonUtil.RequireArray(c["base_mm"], "concrete.base_mm")[0], "concrete.base_mm[0]");
        var pl = JsonUtil.RequireDouble(JsonUtil.RequireArray(c["pedestal_mm"], "concrete.pedestal_mm")[0], "concrete.pedestal_mm[0]");
        var zBottom = JsonUtil.RequireDouble(lay["z_bottom"], "layout.z_bottom");
        var zTopPedestal = JsonUtil.RequireDouble(lay["z_top_pedestal"], "layout.z_top_pedestal");

        double? bottom = null;
        double? top = null;
        double? other = null;

        foreach (var sNode in JsonUtil.RequireArray(lay["sets"], "layout.sets"))
        {
            var s = JsonUtil.RequireObject(sNode, "layout.sets[]");
            var role = JsonUtil.RequireString(s["role"], "set.role");
            var r = JsonUtil.RequireDouble(s["d"], "set.d") / 2.0;
            var start = ToVec3(JsonUtil.RequireArray(s["start"], "set.start"));
            var end = ToVec3(JsonUtil.RequireArray(s["end"], "set.end"));

            foreach (var p in new[] { start, end })
            {
                var zlo = Math.Min(start[2], end[2]) - (role == "pedestal_vertical" ? 0.0 : r);
                var zhi = Math.Max(start[2], end[2]) + (role == "pedestal_vertical" ? 0.0 : r);
                var botGap = zlo - zBottom;
                bottom = bottom.HasValue ? Math.Min(bottom.Value, botGap) : botGap;

                if (role != "base_mesh_xy")
                {
                    var topGap = zTopPedestal - zhi;
                    top = top.HasValue ? Math.Min(top.Value, topGap) : topGap;
                }

                var half = (role == "base_mesh_xy" ? bl : pl) / 2.0;
                var ext = Math.Max(Math.Abs(p[0]), Math.Abs(p[1])) + (role != "pedestal_vertical" ? 0.0 : r);
                if (role == "base_mesh_xy")
                    ext = Math.Max(Math.Abs(p[0]), Math.Abs(p[1]));
                var otherGap = half - ext;
                other = other.HasValue ? Math.Min(other.Value, otherGap) : otherGap;
            }
        }

        return new JsonObject
        {
            ["bottom"] = bottom.HasValue ? JsonUtil.NumberNode(Math.Round(bottom.Value, 3, MidpointRounding.ToEven)) : null,
            ["top"] = top.HasValue ? JsonUtil.NumberNode(Math.Round(top.Value, 3, MidpointRounding.ToEven)) : null,
            ["other"] = other.HasValue ? JsonUtil.NumberNode(Math.Round(other.Value, 3, MidpointRounding.ToEven)) : null,
        };
    }

    private static JsonObject MakeSet(
        string pos,
        string role,
        double d,
        double length,
        string label,
        double[] start,
        double[] end,
        double[] dir,
        long count,
        double step) =>
        new()
        {
            ["pos"] = pos,
            ["role"] = role,
            ["d"] = JsonUtil.NumberNode(d),
            ["length"] = JsonUtil.NumberNode(length),
            ["label"] = label,
            ["start"] = new JsonArray(JsonUtil.NumberNode(start[0]), JsonUtil.NumberNode(start[1]), JsonUtil.NumberNode(start[2])),
            ["end"] = new JsonArray(JsonUtil.NumberNode(end[0]), JsonUtil.NumberNode(end[1]), JsonUtil.NumberNode(end[2])),
            ["dir"] = new JsonArray(JsonUtil.NumberNode(dir[0]), JsonUtil.NumberNode(dir[1]), JsonUtil.NumberNode(dir[2])),
            ["count"] = count,
            ["step"] = JsonUtil.NumberNode(step),
        };

    private static JsonObject Point3(JsonArray arr) =>
        new()
        {
            ["x"] = JsonUtil.DeepCloneNode(arr[0]),
            ["y"] = JsonUtil.DeepCloneNode(arr[1]),
            ["z"] = JsonUtil.DeepCloneNode(arr[2]),
        };

    private static double[] ToVec3(JsonArray arr) =>
        new[]
        {
            JsonUtil.RequireDouble(arr[0], "vec3[0]"),
            JsonUtil.RequireDouble(arr[1], "vec3[1]"),
            JsonUtil.RequireDouble(arr[2], "vec3[2]"),
        };
}
