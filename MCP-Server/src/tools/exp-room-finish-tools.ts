import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * Room finish tools from proposal #174 (wave T-C1). Written from the specification; not yet run in Revit.
 * C# side: MCP/Core/Commands/CommandExecutor.RoomFinishTools.cs, pure logic in MCP/Core/RoomFinishMath.cs
 * (offline tests: tests/RevitMCP.Tests.RoomFinish).
 * Methods: domain/room-finish-element-modeling.md and domain/finish-schedule-governance.md.
 */

const dryRun = {
    type: "boolean",
    default: true,
    description: "Preview without changing the model (default true). Set false only after reviewing the preview.",
};

const roomScope = {
    roomIds: {
        type: "array",
        items: { type: "number" },
        description: "Room ElementIds. Unplaced rooms (area 0 / no location) are skipped and listed.",
    },
    levelId: { type: "number", description: "Use every placed room on this level (when roomIds is omitted)." },
    levelName: { type: "string", description: "Level name (exact); alternative to levelId." },
};

const continueOnError = {
    type: "boolean",
    default: false,
    description:
        "false (default): all-or-nothing, any failed element rolls the whole run back. " +
        "true: the domain's per-element mode, each element in its own sub-transaction; failed ones are rolled back and listed, the rest are kept.",
};

export const expRoomFinishTools: Tool[] = [
    {
        name: "apply_room_finish_color_scheme",
        description:
            "Colour rooms in a plan by a finish value. Colours the rooms of a floor/ceiling plan by one finish field (ceiling | wall | floor | base, or another writable text room parameter) " +
            "using view filters: one filter per distinct value, named <filterPrefix><field>-<value>, rule = string equals on the raw value, " +
            "solid surface and cut fill override in the value's colour. Values that differ only by whitespace (incl. full-width) share one filter " +
            "(its rule ORs the raw spellings). Blank values and '-' get no filter (finish-schedule-governance: no code). " +
            "A re-run updates same-named filters instead of creating duplicates; only filters whose name starts with filterPrefix are touched, " +
            "and filters of an earlier run whose value no longer occurs are reported (StaleFilters), never removed or deleted. " +
            "Identity fields (number, name, level, IFC*) are refused. Room parameters are never modified. " +
            "Needs a solid fill pattern in the document; refused (and reported in the preview) when there is none, when the view does not allow " +
            "graphic overrides, or when its view template controls V/G filters. colorMode byCode = colour derived from the value itself " +
            "(stable across runs and models); even = hues spread evenly over the sorted values. Room colours show only when Rooms > Interior Fill is visible.",
        inputSchema: {
            type: "object",
            properties: {
                field: {
                    type: "string",
                    description: "ceiling | wall | floor | base, or the name of a writable text room parameter. Identity fields (number, name, level, IFC*) are refused.",
                },
                viewId: { type: "number", description: "Floor or ceiling plan ElementId. Default: the active view." },
                colorMode: { type: "string", enum: ["byCode", "even"], default: "byCode" },
                filterPrefix: { type: "string", default: "粉刷-", description: "Prefix of the filter names this tool owns. Must not be empty." },
                dryRun,
            },
            required: ["field"],
        },
    },
    {
        name: "copy_room_finish_values",
        description:
            "Copy room finish values to other rooms. Copies the finish values of one source room to many target rooms. Default fields: the four room finishes (ceiling, wall, floor, base: " +
            "the built-in room finish parameters, falling back to 天花板塗層 / 牆面塗層 / 樓板塗層 / 踢腳 as remap_room_finish_codes does); " +
            "other writable text parameters can be named. Lists only fields that really change: {Room, Field, Old, New, CodeDiff} " +
            "(CodeDiff = '+'-token difference, e.g. '-F1 +F3'). A blank source value is not copied unless copyBlank=true (then it writes an empty string). " +
            "Identity fields (number, name, level, IFC*) are refused for the whole call; targets missing a field, or where it is read-only, are skipped and listed. " +
            "One transaction, all-or-nothing; re-running finds nothing to change.",
        inputSchema: {
            type: "object",
            properties: {
                sourceRoomId: { type: "number" },
                targetRoomIds: { type: "array", items: { type: "number" } },
                fields: {
                    type: "array",
                    items: { type: "string" },
                    description: "ceiling | wall | floor | base or text parameter names. Default: the four finishes.",
                },
                copyBlank: { type: "boolean", default: false },
                dryRun,
            },
            required: ["sourceRoomId", "targetRoomIds"],
        },
    },
    {
        name: "create_room_finish_walls",
        description:
            "Create finish walls inside rooms. Builds them along the Finish boundary, island loops (columns, shafts) included " +
            "(domain/room-finish-element-modeling.md step 1). All-line loops: cleaned (edges <= 1 mm dropped, collinear edges merged), every edge offset " +
            "into the room by half the wall thickness (walls sit on their centre line) and corners re-joined at the intersection of neighbouring offset edges. " +
            "Loops with arcs: each curve offset on its own, corners NOT trimmed (reported as a warning). Edges shorter than 10 mm after offset are skipped. " +
            "Basic wall types only. Height: top level + topOffsetMm, or heightMm (top must be >= 1 mm above base; minimum 10 mm). Base level defaults to " +
            "each room's level. Room Bounding is switched off on every new wall so room areas do not change. " +
            "Re-run: a wall of the same type on the same base level with the same end points (2 mm) is reported as already existing and not created again. " +
            "Requires roomIds or levelId/levelName (no whole-model default).",
        inputSchema: {
            type: "object",
            properties: {
                ...roomScope,
                wallTypeId: { type: "number", description: "Basic wall type ElementId." },
                baseLevelId: { type: "number" },
                baseLevelName: { type: "string" },
                baseOffsetMm: { type: "number", default: 0 },
                topLevelId: { type: "number" },
                topLevelName: { type: "string" },
                topOffsetMm: { type: "number", default: 0 },
                heightMm: { type: "number", description: "Wall height when no top level is given (>= 1)." },
                continueOnError,
                dryRun,
            },
            required: ["wallTypeId"],
        },
    },
    {
        name: "create_room_finish_slabs",
        description:
            "Create finish floors, ceilings, thresholds or roofs. Builds slab-like finish elements from room Finish boundaries (domain/room-finish-element-modeling.md steps 4-7). mode: " +
            "floor = floor from the outer loop with island loops cut out, offsetMm above the level; " +
            "ceiling = a floor-type slab whose UNDERSIDE sits ceilingHeightMm above the level (top offset = ceiling height + type thickness); " +
            "threshold = one slab per door that opens into one of the rooms (any phase), only doors hosted by straight walls, width = door family width " +
            "(never the rough width), depth = host wall thickness, centred on the wall centre line at the door; " +
            "roof = flat footprint roof from the outer loop, no edge defines slope, offsetMm above the level. " +
            "Floor types must not be foundation slabs. Re-run: an element of the same type, level, offset and plan extents (2 mm) is reported as " +
            "already existing and not created again. Requires roomIds or levelId/levelName.",
        inputSchema: {
            type: "object",
            properties: {
                ...roomScope,
                mode: { type: "string", enum: ["floor", "ceiling", "threshold", "roof"], default: "floor" },
                floorTypeId: { type: "number", description: "Floor type for floor / ceiling / threshold." },
                roofTypeId: { type: "number", description: "Roof type for roof mode." },
                offsetMm: { type: "number", default: 0, description: "Offset from the level (floor, roof)." },
                ceilingHeightMm: { type: "number", description: "Required for ceiling: height of the slab underside above the level." },
                continueOnError,
                dryRun,
            },
        },
    },
];
