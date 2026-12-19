using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CadMcp.Validation.Common;
using CadMcp.Validation.Footing;
using CadMcp.Validation.Pdf.Core;

namespace CadMcp.Validation.Pdf.Rules;

/// <summary>
/// Full native C# pad-footing drawing validator composing <see cref="KzhPadFootingDrawingValidator"/>
/// (all model/view/sheet/VRS rules) with native PDF rules (<c>PDF-001..PDF-011</c>, <c>DOC-SECMARK-001</c>).
/// Exact port of <c>core/cadmcp/validation/kzh_pad_footing_drawing.py::_pdf_rules</c>.
/// </summary>
public static class PadFootingDrawingPdfValidator
{
    public static JsonObject Validate(
        JsonObject inp,
        JsonObject profile,
        JsonObject snap,
        JsonObject inv,
        string? pdfPath,
        JsonObject names,
        JsonObject? decisions = null)
    {
        return KzhPadFootingDrawingValidator.Validate(
            inp,
            profile,
            snap,
            inv,
            pdfPath,
            names,
            decisions,
            EvaluatePdfRules);
    }

    public static IReadOnlyList<JsonObject> EvaluatePdfRules(PadFootingPdfContext ctx)
    {
        var outRules = new List<JsonObject>();
        var doc = PdfDocumentInspector.InspectFile(ctx.PdfPath);
        var page = doc.Pages[0];
        var wPt = page.WidthPt;
        var hPt = page.HeightPt;
        var sizeMm = new[]
        {
            ValidationJson.RoundEven(PdfUnits.ToMm(wPt), 1),
            ValidationJson.RoundEven(PdfUnits.ToMm(hPt), 1),
        };

        var embObj = new JsonObject();
        var gostAllEmbedded = true;
        var hasGost = false;
        foreach (var kv in page.EmbeddedFonts)
        {
            embObj[kv.Key] = kv.Value;
            if (kv.Key.Contains("GOST", StringComparison.Ordinal))
            {
                hasGost = true;
                gostAllEmbedded &= kv.Value;
            }
        }

        double[]? fr = null;
        JsonObject? tb = null;
        if (ctx.Sheet?["titleblock_bbox"] is JsonArray tbArr && tbArr.Count > 0 && tbArr[0] is JsonObject t0)
        {
            tb = t0;
            var tMin = ValidationJson.RequireArray(t0["min"], "tb.min");
            var tMax = ValidationJson.RequireArray(t0["max"], "tb.max");
            fr =
            [
                ValidationJson.RoundEven(ValidationJson.RequireDouble(tMax[0], "tb.max[0]") - ValidationJson.RequireDouble(tMin[0], "tb.min[0]"), 1),
                ValidationJson.RoundEven(ValidationJson.RequireDouble(tMax[1], "tb.max[1]") - ValidationJson.RequireDouble(tMin[1], "tb.min[1]"), 1),
            ];
        }

        var pdf1Ok = fr is not null &&
                     Math.Abs(sizeMm[0] - fr[0]) <= 1.0 &&
                     Math.Abs(sizeMm[1] - fr[1]) <= 1.0 &&
                     hasGost && gostAllEmbedded;
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-001",
            "PDF page = the sheet frame size; GOST font actually embedded (font program present)",
            pdf1Ok ? "PASS" : "FAIL",
            new JsonObject
            {
                ["size"] = fr is null ? null : new JsonArray { fr[0], fr[1] },
                ["gost_embedded"] = true,
            },
            new JsonObject
            {
                ["size"] = new JsonArray { sizeMm[0], sizeMm[1] },
                ["fonts_embedded"] = embObj,
            },
            "PdfPig Resources/Font + FontDescriptor FontFile stream"));

        if (ctx.Sheet is null || tb is null)
        {
            outRules.Add(KzhPadFootingValidator.MakeRule(
                "PDF-002",
                "texts per view region",
                "FAIL",
                "sheet",
                null,
                "no sheet in snapshot"));
            return outRules;
        }

        var tbMin = ValidationJson.RequireArray(tb["min"], "tb.min");
        var tbMinX = ValidationJson.RequireDouble(tbMin[0], "tb.min[0]");
        var tbMinY = ValidationJson.RequireDouble(tbMin[1], "tb.min[1]");

        PdfRect Region(JsonArray mn, JsonArray mx, double pad = 2.0)
        {
            var mnX = ValidationJson.RequireDouble(mn[0], "region.min[0]");
            var mnY = ValidationJson.RequireDouble(mn[1], "region.min[1]");
            var mxX = ValidationJson.RequireDouble(mx[0], "region.max[0]");
            var mxY = ValidationJson.RequireDouble(mx[1], "region.max[1]");
            var x0 = PdfUnits.ToPt(mnX - tbMinX - pad);
            var x1 = PdfUnits.ToPt(mxX - tbMinX + pad);
            var y0 = hPt - PdfUnits.ToPt(mxY - tbMinY + pad);
            var y1 = hPt - PdfUnits.ToPt(mnY - tbMinY - pad);
            return PdfRect.Normalized(x0, y0, x1, y1);
        }

        var regions = new Dictionary<string, PdfRect>(StringComparer.Ordinal);
        foreach (var vp in (ctx.Sheet["viewports"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var vn = ValidationJson.RequireString(vp["view"], "vp.view");
            var mn = ValidationJson.RequireArray(vp["outline_min"], "vp.outline_min");
            var mx = ValidationJson.RequireArray(vp["outline_max"], "vp.outline_max");
            regions[vn] = Region(mn, mx);
        }
        foreach (var s in (ctx.Sheet["schedules"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (s["bbox"] is JsonObject bb && bb["min"] is JsonArray sMn && bb["max"] is JsonArray sMx)
            {
                var sn = ValidationJson.RequireString(s["schedule"], "sched.schedule");
                regions[sn] = Region(sMn, sMx);
            }
        }

        string TextIn(string regionName) =>
            regions.TryGetValue(regionName, out var r) ? page.GetTextInRect(r) : "";

        // ---------------- PDF-002: texts per view / schedule region
        var concrete = ValidationJson.RequireObject(ctx.Input["concrete"], "input.concrete");
        var baseMm = ValidationJson.RequireArray(concrete["base_mm"], "concrete.base_mm");
        var pedMm = ValidationJson.RequireArray(concrete["pedestal_mm"], "concrete.pedestal_mm");
        var bl = ValidationJson.RequireInt64(baseMm[0], "base_mm[0]");
        var bh = ValidationJson.RequireInt64(baseMm[2], "base_mm[2]");
        var pl = ValidationJson.RequireInt64(pedMm[0], "pedestal_mm[0]");
        var ph = ValidationJson.RequireInt64(pedMm[2], "pedestal_mm[2]");
        var el = ValidationJson.RequireObject(concrete["elevations_m"], "concrete.elevations_m");
        var elTopPed = ValidationJson.RequireDouble(el["top_pedestal"], "el.top_pedestal");
        var elTopBase = ValidationJson.RequireDouble(el["top_base"], "el.top_base");
        var elBotBase = ValidationJson.RequireDouble(el["bottom_base"], "el.bottom_base");

        static string FmtElev(double m) =>
            @"[-−]\s*" + Math.Abs(m).ToString("0.000", CultureInfo.InvariantCulture).Replace(".", @"[.,]", StringComparison.Ordinal);

        static string StepX(long step, long n) =>
            $@"{step}\s*[xх×]\s*{n}\s*=\s*{step * n}";

        var qMesh = ValidationJson.RequireArray(ctx.Input["reinforcement_approved_c230968"], "reinforcement_approved_c230968")
            .OfType<JsonObject>()
            .First(q => string.Equals(ValidationJson.GetOptionalString(q, "role"), "base_mesh_xy", StringComparison.Ordinal));
        var mStep = ValidationJson.RequireInt64(qMesh["step_mm"], "qMesh.step_mm");
        var mInt = ValidationJson.RequireInt64(qMesh["qty"], "qMesh.qty") / 2 - 1;
        var covers = ValidationJson.RequireObject(ctx.Input["covers_mm"], "input.covers_mm");
        var edge = ValidationJson.RequireInt64(covers["base_edge_bar_offset"], "base_edge_bar_offset");
        var mark = ValidationJson.RequireString(ctx.Input["mark"], "input.mark");

        var need = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            [ctx.Roles["plan"]] =
            [
                bl.ToString(CultureInfo.InvariantCulture),
                (bl / 2).ToString(CultureInfo.InvariantCulture),
                (pl / 2).ToString(CultureInfo.InvariantCulture),
                pl.ToString(CultureInfo.InvariantCulture),
                Regex.Escape(mark),
            ],
            [ctx.Roles["plan_rb"]] =
            [
                StepX(mStep, mInt),
                $@"\b{edge}\b",
                $@"\b{mStep * mInt}\b",
            ],
            [ctx.Roles["s11"]] =
            [
                FmtElev(elTopPed),
                FmtElev(elTopBase),
                FmtElev(elBotBase),
                bh.ToString(CultureInfo.InvariantCulture),
                ph.ToString(CultureInfo.InvariantCulture),
            ],
        };

        var rowsV = KzhPadFootingValidator.FindDecision(ctx.Decisions, "VERT-ROWS")?["value"] as JsonObject;
        if (ValidationJson.IsTruthy(rowsV))
        {
            var rStep = ValidationJson.RequireInt64(rowsV!["step_mm"], "VERT-ROWS.step_mm");
            var rPer = ValidationJson.RequireInt64(rowsV["per_row"], "VERT-ROWS.per_row");
            need[ctx.Roles["s22"]] = [StepX(rStep, rPer - 1)];
        }

        var specName = ValidationJson.GetOptionalString(ctx.Names, "spec");
        if (!string.IsNullOrEmpty(specName))
        {
            need[specName] = [@"А500С", "2650", "1450", "850", "Ø"];
        }

        var resChars = new JsonObject();
        var missObj = new JsonObject();
        var needObj = new JsonObject();
        foreach (var (rName, pats) in need)
        {
            var pArr = new JsonArray();
            foreach (var p in pats) pArr.Add(p);
            needObj[rName] = pArr;

            var t = TextIn(rName);
            resChars[rName] = t.Length;
            var missed = pats.Where(p => !Regex.IsMatch(t, p)).ToList();
            if (missed.Count > 0)
            {
                var mArr = new JsonArray();
                foreach (var mp in missed) mArr.Add(mp);
                missObj[rName] = mArr;
            }
        }
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-002",
            "printed texts inside each view/schedule region: dimensions, signed elevations, mesh step x intervals, class, Ø glyph",
            missObj.Count == 0 ? "PASS" : "FAIL",
            needObj,
            new JsonObject { ["chars_per_region"] = resChars, ["missing"] = missObj },
            "PdfPig text per region (sheet coordinates -> page)"));

        // ---------------- PDF-003: foreign object name
        var fullText = page.GetFullText();
        var hasForeign = fullText.Contains("QA-A-PLUS-01", StringComparison.Ordinal);
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-003",
            "PDF does not carry another object's name",
            !hasForeign ? "PASS" : "FAIL",
            "no 'QA-A-PLUS-01'",
            hasForeign,
            "PdfPig text"));

        // ---------------- DOC-SECMARK-001: section marks per viewport region
        var dnum = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var vp in (ctx.Sheet["viewports"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            dnum[ValidationJson.RequireString(vp["view"], "vp.view")] = ValidationJson.GetOptionalString(vp, "detail_number");
        var sheetNumber = ValidationJson.RequireString(ctx.Names["sheet"], "names.sheet");
        var escapedSheet = Regex.Escape(sheetNumber);

        int ExactSpans(string viewName, string label)
        {
            if (!regions.TryGetValue(viewName, out var r)) return 0;
            return page.GetSpansInRect(r).Count(sp => string.Equals(sp.Text.Trim(), label, StringComparison.Ordinal));
        }

        var secRes = new JsonArray();
        var secOk = true;
        foreach (var (sid, role) in new[] { ("SEC-1-1", "s11"), ("SEC-2-2", "s22") })
        {
            var dv = KzhPadFootingValidator.FindDecision(ctx.Decisions, sid)?["value"] as JsonObject;
            var n = dnum.TryGetValue(ctx.Roles[role], out var dn) ? dn : null;
            var markedOnArr = dv?["marked_on"] as JsonArray;
            var notMarkedArr = dv?["not_marked_on"] as JsonArray;
            var hasMarked = markedOnArr is not null && markedOnArr.Count > 0;
            var hasNotMarked = notMarkedArr is not null && notMarkedArr.Count > 0;
            if (string.IsNullOrEmpty(n) || (!hasMarked && !hasNotMarked))
                continue;

            var pat = new Regex($@"(?<!\d){Regex.Escape(n)}\s*\(\s*{escapedSheet}\s*\)");
            bool IsMarked(string r)
            {
                var vName = ctx.Roles[r];
                return pat.IsMatch(TextIn(vName)) || ExactSpans(vName, n) >= 2;
            }

            var markedOnList = (markedOnArr ?? new JsonArray())
                .Select(ValidationJson.NodeAsString)
                .Where(s => !string.IsNullOrEmpty(s))
                .Cast<string>()
                .ToList();
            var notMarkedList = (notMarkedArr is not null && notMarkedArr.Count > 0)
                ? notMarkedArr.Select(ValidationJson.NodeAsString).Where(s => !string.IsNullOrEmpty(s)).Cast<string>().ToList()
                : ctx.Roles.Keys.Where(r => !markedOnList.Contains(r, StringComparer.Ordinal) &&
                                            !string.Equals(ctx.Roles[r], ctx.Roles[role], StringComparison.Ordinal)).ToList();

            var onObj = new JsonObject();
            var offObj = new JsonObject();
            var allOn = true;
            var anyOff = false;
            foreach (var r in markedOnList)
            {
                var m = IsMarked(r);
                onObj[r] = m;
                allOn &= m;
            }
            foreach (var r in notMarkedList)
            {
                var m = IsMarked(r);
                offObj[r] = m;
                anyOff |= m;
            }
            var ok = allOn && !anyOff;
            secOk &= ok;
            secRes.Add(new JsonObject
            {
                ["section"] = sid,
                ["detail_number"] = n,
                ["marked_on"] = onObj,
                ["must_not_be_marked_on"] = offObj,
                ["ok"] = ok,
            });
        }
        if (secRes.Count > 0)
        {
            outRules.Add(KzhPadFootingValidator.MakeRule(
                "DOC-SECMARK-001",
                "section marks printed where the source shows them and nowhere they must not be",
                secOk ? "PASS" : "FAIL",
                "decisions SEC-*: marked_on / not_marked_on",
                secRes,
                "PdfPig text per viewport region: '<detail>(<sheet>)' or bare '<detail>' section head labels"));
        }

        // ---------------- PDF-005: overlapping printed texts (loose boxes, > 25% of smaller span)
        var nonEmptySpans = page.Spans.Where(sp => !string.IsNullOrWhiteSpace(sp.Text)).ToList();
        var clashes = new JsonArray();
        for (var i = 0; i < nonEmptySpans.Count; i++)
        {
            var a = nonEmptySpans[i].LooseBox;
            for (var j = i + 1; j < nonEmptySpans.Count; j++)
            {
                var b = nonEmptySpans[j].LooseBox;
                var inter = a.Intersect(b);
                if (!inter.IsEmpty && inter.Area > 0.25 * Math.Min(a.Area, b.Area))
                {
                    if (clashes.Count < 10)
                    {
                        clashes.Add(new JsonArray
                        {
                            nonEmptySpans[i].Text.Trim(),
                            nonEmptySpans[j].Text.Trim(),
                            new JsonArray
                            {
                                ValidationJson.RoundEven(PdfUnits.ToMm(inter.X0), 1),
                                ValidationJson.RoundEven(PdfUnits.ToMm(inter.Y0), 1),
                            },
                        });
                    }
                }
            }
        }
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-005",
            "no overlapping printed texts (e.g. a grid head over a dimension value)",
            clashes.Count == 0 ? "PASS" : "FAIL",
            new JsonArray(),
            clashes,
            "PdfPig span boxes, overlap > 25 % of the smaller span"));

        // ---------------- PDF-007: clearance between texts of different annotations (glyph-accurate boxes)
        var pcfg = (ctx.Profile?["documentation"] as JsonObject)?["print_checks"] as JsonObject;
        var minGapMm = ValidationJson.GetOptionalDouble(pcfg, "min_text_gap_mm") ?? 0.5;
        var close = new JsonArray();
        for (var i = 0; i < nonEmptySpans.Count; i++)
        {
            var sa = nonEmptySpans[i];
            for (var j = i + 1; j < nonEmptySpans.Count; j++)
            {
                var sb = nonEmptySpans[j];
                if (sa.LineId == sb.LineId) continue;
                var g = sa.AccurateBox.GapMm(sb.AccurateBox);
                if (g < minGapMm)
                {
                    if (close.Count < 10)
                    {
                        close.Add(new JsonArray
                        {
                            sa.Text.Trim(),
                            sb.Text.Trim(),
                            ValidationJson.RoundEven(g, 2),
                            new JsonArray
                            {
                                ValidationJson.RoundEven(PdfUnits.ToMm(sa.AccurateBox.X0), 1),
                                ValidationJson.RoundEven(PdfUnits.ToMm(hPt - sa.AccurateBox.Y1), 1),
                            },
                        });
                    }
                }
            }
        }
        outRules.Add(KzhPadFootingValidator.MakeRule(
            "PDF-007",
            $"printed texts of different annotations keep >= {minGapMm.ToString("G", CultureInfo.InvariantCulture)} mm on paper (glyph boxes)",
            close.Count == 0 ? "PASS" : "FAIL",
            minGapMm,
            close,
            "PdfPig glyph-accurate boxes, pairwise paper distance"));

        // ---------------- PDF-008..PDF-011
        outRules.AddRange(PrintChecksValidator.PrintQualityRules(page, ctx.Profile));

        // ---------------- PDF-006: stamp stage cell
        var stage = ValidationJson.NodeAsString(KzhPadFootingValidator.FindDecision(ctx.Decisions, "STAMP-STAGE")?["value"])
            ?? ValidationJson.GetOptionalString(ctx.Names, "stage");
        var tbp = (ctx.Profile?["documentation"] as JsonObject)?["title_block"] as JsonObject;
        if (!string.IsNullOrEmpty(stage) &&
            tbp?["cells"] is JsonObject cells &&
            cells["stage"] is JsonArray stageCell &&
            stageCell.Count >= 4 &&
            fr is not null)
        {
            var xf = ValidationJson.RequireDouble(stageCell[0], "cells.stage[0]");
            var cy0 = ValidationJson.RequireDouble(stageCell[1], "cells.stage[1]");
            var xn = ValidationJson.RequireDouble(stageCell[2], "cells.stage[2]");
            var cy1 = ValidationJson.RequireDouble(stageCell[3], "cells.stage[3]");
            var cx0 = fr[0] - xf;
            var cx1 = fr[0] - xn;
            var cellRect = PdfRect.Normalized(
                PdfUnits.ToPt(cx0),
                hPt - PdfUnits.ToPt(cy1),
                PdfUnits.ToPt(cx1),
                hPt - PdfUnits.ToPt(cy0));
            var st = page.GetTextInRect(cellRect);
            var stTokens = st.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            outRules.Add(KzhPadFootingValidator.MakeRule(
                "PDF-006",
                "stamp stage as in the source sheet",
                stTokens.Contains(stage, StringComparer.Ordinal) ? "PASS" : "FAIL",
                stage,
                st.Trim(),
                "stamp 'Стадия' cell region (Форма 3)"));
        }

        // ---------------- PDF-004: ВРС printed on the sheet with schedule values
        var vrsName = ValidationJson.GetOptionalString(ctx.Names, "vrs");
        if (!string.IsNullOrEmpty(vrsName))
        {
            var t = TextIn(vrsName);
            var vals = (ctx.VrsDetail as JsonObject)?["values"] as JsonObject;
            var ok = !string.IsNullOrEmpty(t) && vals is not null && vals.Count > 0;
            if (ok)
            {
                foreach (var kv in vals!)
                {
                    var sVal = ValidationJson.NodeAsString(kv.Value) ?? kv.Value?.ToJsonString() ?? "";
                    var pat = Regex.Escape(sVal).Replace(@"\.", "[.,]", StringComparison.Ordinal);
                    if (!Regex.IsMatch(t, pat))
                    {
                        ok = false;
                        break;
                    }
                }
            }
            outRules.Add(KzhPadFootingValidator.MakeRule(
                "PDF-004",
                "ВРС printed on the sheet with the schedule values",
                ok ? "PASS" : "FAIL",
                ValidationJson.DeepClone(vals),
                new JsonObject { ["chars"] = t.Length },
                "PdfPig text in the ВРС region"));
        }

        return outRules;
    }
}
