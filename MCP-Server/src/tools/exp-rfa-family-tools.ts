import { Tool } from "@modelcontextprotocol/sdk/types.js";

/**
 * RFA family-editor tools, second batch (experimental module; harvested from a contributor fork,
 * not yet verified in a live Revit session). They operate on the ACTIVE family document, like the
 * ten stable rfa_* tools in rfa-family-tools.ts.
 * C# handlers: MCP/Core/Commands/CommandExecutor.RfaFamily4..15.cs.
 * Units: length mm, angle degrees, area m2, volume m3.
 */


const profileLoopSchema = {
    type: "object",
    description:
        "One closed loop. Give exactly one of: points (polyline, auto-closed), rectangle, or circle. " +
        "Coordinates are 2D [u, v] in mm on the sketch plane (XY: u=X, v=Y; XZ: u=X, v=Z; YZ: u=Y, v=Z; " +
        "referencePlane: u/v along the plane's own X/Y vectors from its origin). " +
        "Curved Rhino edges must be discretised into points, except full circles.",
    properties: {
        points: {
            type: "array",
            items: { type: "array", items: { type: "number" }, minItems: 2, maxItems: 2 },
            description: "Polyline vertices [[u, v], ...] in mm, at least 3. The loop closes automatically.",
        },
        rectangle: {
            type: "object",
            properties: {
                center: { type: "array", items: { type: "number" }, description: "[u, v] in mm. Default [0, 0]." },
                width: { type: "number", description: "Size along u, mm." },
                height: { type: "number", description: "Size along v, mm." },
            },
        },
        circle: {
            type: "object",
            properties: {
                center: { type: "array", items: { type: "number" }, description: "[u, v] in mm." },
                radius: { type: "number", description: "Radius in mm." },
                diameterParameter: {
                    type: "string",
                    description:
                        "Optional (rfa_create_extrusion / rfa_create_blend only): length family parameter whose current value equals 2 × radius. " +
                        "After the form is built, a diameter dimension on the sketch arcs is labelled with it so the circle follows the parameter, then a +10 mm flex self-check runs (rolled back). " +
                        "Use a formula parameter (e.g. \"Outer Diameter - 4 mm\") for an inner/void circle that must track another diameter. On failure the form is kept with a fixed diameter and a warning.",
                },
            },
        },
    },
};

export const expRfaFamilyTools: Tool[] = [
    {
        name: "rfa_create_symbolic_line",
        description:
            "Create a symbolic line (straight line or 3-point arc) in the active family document, and constrain it to reference planes. " +
            "Symbolic lines are the family's 2D representation (door elevation swing, plan swing arc); they show only in views parallel to hostPlane. " +
            "Constraints work like rfa_create_reference_line: align a part to a plane, or dimension it with a length parameter, so the line follows the family parameters. " +
            "Constraints on an existing symbolic line cannot be re-hosted through the API — to change what a line follows, delete it (rfa_delete_elements) and redraw it here. " +
            "As with reference lines, an unconstrained end is held by Revit's automatic sketch dimensions to nearby planes and may move with them; constrain both ends when it matters. " +
            "Batch form: pass `polylines` instead of line/arc to draw many outlines (e.g. a furniture plan) in ONE call and ONE transaction — each consecutive point pair becomes one straight symbolic line on hostPlane; " +
            "segments shorter than max(0.5 mm, Revit's short-curve tolerance) are skipped and counted; at most 2000 segments per call; if any segment fails the whole batch is rolled back and the error names the polyline/segment index. " +
            "Batch form takes no constraints and returns totalCreated, skipped, ids per polyline and the bounding box (mm) of everything drawn. " +
            "Single arcs can carry radiusParameter (current value must equal the arc radius) so a plan circle follows a parameter; combine with a center constraint to keep it in place.",
        inputSchema: {
            type: "object",
            properties: {
                hostPlane: { type: "string", description: "Reference plane the line lies in (its work plane), e.g. \"Interior\" for a door elevation swing." },
                radiusParameter: { type: "string", description: "Arc only (not batch): length parameter labelling the radius. Its current value must equal the arc radius." },
                polylines: {
                    type: "array",
                    description: "Batch form. Mutually exclusive with line, arc and constraints. Every point must lie on hostPlane (0.5 mm tolerance). subcategory applies to all lines.",
                    items: {
                        type: "object",
                        properties: {
                            pointsMm: {
                                type: "array",
                                items: { type: "array", items: { type: "number" } },
                                description: "At least 2 points, each [x, y, z] mm.",
                            },
                            closed: { type: "boolean", description: "Also draw last point -> first point (needs 3+ points). Default false.", default: false },
                        },
                        required: ["pointsMm"],
                    },
                },
                line: {
                    type: "object",
                    properties: {
                        startMm: { type: "array", items: { type: "number" }, description: "[x, y, z] mm" },
                        endMm: { type: "array", items: { type: "number" }, description: "[x, y, z] mm" },
                    },
                },
                arc: {
                    type: "object",
                    properties: {
                        startMm: { type: "array", items: { type: "number" } },
                        midMm: { type: "array", items: { type: "number" } },
                        endMm: { type: "array", items: { type: "number" } },
                    },
                    description: "3-point arc, [x, y, z] mm.",
                },
                subcategory: {
                    type: "string",
                    description: "Subcategory of the family category that sets the line style, e.g. \"Elevation Swing\". Optional suffix \" [projection]\" (default) or \" [cut]\". Omit for the category default.",
                },
                constraints: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            target: { type: "string", enum: ["curve", "start", "end", "center"], description: "Which part to constrain. Default curve." },
                            referencePlane: { type: "string" },
                            distanceParameter: { type: "string", description: "Length parameter for the distance. Omit to align and lock (the part must lie on the plane)." },
                            viewName: { type: "string", description: "View for the alignment/dimension. Auto-picked (elevations first) when omitted." },
                        },
                        required: ["referencePlane"],
                    },
                },
            },
            required: ["hostPlane"],
        },
    },
    {
        name: "rfa_save_as",
        description:
            "Save the active family document to a .rfa file. The active document then points at that file. " +
            "filePath must be an absolute path in an existing folder; an existing file is refused unless overwrite is true. " +
            "Use it to keep the original family untouched by saving the edited one under a new name.",
        inputSchema: {
            type: "object",
            properties: {
                filePath: { type: "string", description: "Absolute path of the .rfa to write (\".rfa\" is appended when no extension is given)." },
                overwrite: { type: "boolean", description: "Replace the file if it already exists. Default false.", default: false },
            },
            required: ["filePath"],
        },
    },
    {
        name: "rfa_new_family",
        description:
            "Create a new family document from a template. Builds the family from a .rft, saves it to savePath, then opens it as the active document so the other rfa_* tools work on it. " +
            "Give exactly one of templatePath (absolute .rft path) or templateName (file name searched under Revit's family template folder, e.g. \"Metric Generic Model\"); " +
            "when the name is not found the error lists available templates. savePath must be an absolute path in an existing folder; an existing file is refused unless overwrite is true, " +
            "and a file currently open in Revit is always refused. If Revit cannot activate the new document, the error says whether the file was saved so it can be opened by hand.",
        inputSchema: {
            type: "object",
            properties: {
                templatePath: { type: "string", description: "Absolute path of a family template (.rft)." },
                templateName: { type: "string", description: "Template file name with or without \".rft\", searched recursively under Revit's family template folder." },
                savePath: { type: "string", description: "Absolute path of the .rfa to write (\".rfa\" is appended when no extension is given)." },
                overwrite: { type: "boolean", description: "Replace savePath if it already exists. Default false.", default: false },
            },
            required: ["savePath"],
        },
    },
    {
        name: "rfa_open_family",
        description:
            "Open a family file as the active document. Opens an existing .rfa in Revit (or switches to it when it is already open) so the other rfa_* tools work on it. " +
            "Returns category, placement type, types and wasAlreadyOpen. filePath must be an absolute path to an existing .rfa.",
        inputSchema: {
            type: "object",
            properties: {
                filePath: { type: "string", description: "Absolute path of the .rfa to open." },
            },
            required: ["filePath"],
        },
    },
    {
        name: "rfa_load_into_project",
        description:
            "Load the active family into an open project. Equivalent to the family editor's Load into Project: the active family document is loaded into a project (.rvt) already open in the same Revit session. " +
            "targetProject matches a project title (with or without \".rvt\") or full path; when omitted, the only open project is used and the error lists the candidates if there are none or several. " +
            "If a family with the same name and category already existed in the project it is reloaded (wasReload: true); Revit may give the reloaded family a new element id (familyIdChanged: true) while type ids stay the same. overwriteParameterValues decides whether existing type parameter values are replaced. " +
            "Returns the family name and id in the project, its types and category. The family editor stays the active document unless activateProject is true. " +
            "A family that was never saved loads under its temporary title (e.g. \"Family1\"); use rfa_save_as first to give it a proper name.",
        inputSchema: {
            type: "object",
            properties: {
                targetProject: { type: "string", description: "Title (with or without \".rvt\") or full path of an open project document. Optional when exactly one project is open." },
                overwriteParameterValues: {
                    type: "boolean",
                    description: "When the family already exists in the project, overwrite its existing type parameter values with the family's. Default false.",
                    default: false,
                },
                activateProject: {
                    type: "boolean",
                    description: "After loading, switch Revit's active document to the target project. A failed switch is reported in warnings, not as an error; a project that was never saved (no file path) cannot be switched to. Default false.",
                    default: false,
                },
            },
        },
    },
    {
        name: "rfa_create_revolution",
        description:
            "Create a revolution in the active family document. Spins a solid or void from one or more closed 2D profiles (extra loops inside the first become holes) around an axis line. " +
            "Sketch on plane XY/XZ/YZ (+ planeOffsetMm) or on a named reference plane. The axis is given in the SAME 2D [u, v] mm coordinates as the profiles, so it always lies in the sketch plane " +
            "(e.g. on plane XZ, axis {start: [0, 0], end: [0, 1000]} is the vertical Z axis). " +
            "Every profile must stay on one side of the axis; touching the axis is allowed (that is how you get a solid with no centre hole). A profile that crosses the axis is rejected before Revit is called, with the loop index and how far it crosses. " +
            "startAngleDeg/endAngleDeg default to 0/360; the span must be between 0.01° and 360°. " +
            "Returns the angles read back from the element and its bounding box in mm as a self-check. " +
            "Optionally assign a material and bind startAngle/endAngle/material/visible to existing family parameters.",
        inputSchema: {
            type: "object",
            properties: {
                profiles: { type: "array", items: profileLoopSchema, description: "Closed loops; the first is the outer boundary. All must lie on one side of the axis." },
                plane: { type: "string", enum: ["XY", "XZ", "YZ"], description: "Sketch plane when referencePlane is not given. Default XY." },
                planeOffsetMm: { type: "number", description: "Offset of the sketch plane along its normal axis, mm. Default 0." },
                referencePlane: { type: "string", description: "Sketch on this named reference plane instead of plane/planeOffsetMm (keeps the form hosted on it)." },
                axis: {
                    type: "object",
                    description: "Revolution axis as a line in the sketch plane's 2D coordinates (mm). Reversing the axis (swapping start and end) does NOT flip the sweep: observed on plane XZ, axis [0, 0]→[0, 1000] and [0, 1000]→[0, 0] with angles 0–90 both give a solid in the +X/+Y quadrant. To get the other side, change startAngleDeg/endAngleDeg (e.g. 270–360).",
                    properties: {
                        start: { type: "array", items: { type: "number" }, minItems: 2, maxItems: 2, description: "[u, v] in mm." },
                        end: { type: "array", items: { type: "number" }, minItems: 2, maxItems: 2, description: "[u, v] in mm; must differ from start." },
                    },
                    required: ["start", "end"],
                },
                startAngleDeg: { type: "number", description: "Start angle in degrees. Default 0.", default: 0 },
                endAngleDeg: { type: "number", description: "End angle in degrees. Default 360.", default: 360 },
                isSolid: { type: "boolean", description: "true = solid (default), false = void.", default: true },
                material: { type: "string", description: "Material name that already exists in the family document (solid only). Create it first with rfa_create_material if missing." },
                associate: {
                    type: "object",
                    description: "Bind revolution properties to family parameters, e.g. {\"endAngle\": \"Sweep Angle\", \"material\": \"Body Material\"}. Keys: startAngle, endAngle (angle params), material (material param), visible (yes/no param).",
                    additionalProperties: { type: "string" },
                },
            },
            required: ["profiles", "axis"],
        },
    },
    {
        name: "rfa_create_swept_blend",
        description:
            "Create a swept blend in the active family document. Lofts from startProfile to endProfile (one closed loop each, any shapes) along ONE path curve " +
            "(transitions, tapered ducts, horns, curved tapering arms). " +
            "Path: exactly one of path ({line: {start, end}} or {arc: {start, mid, end}}, [x, y, z] mm in family coordinates) or pathReferenceLineId " +
            "(one reference line from rfa_create_reference_line, so the form follows the line when parameters move it). A swept blend path is a single curve: " +
            "for a polyline or multi-segment path, split it into several swept blends. " +
            "Profiles are drawn in 2D [u, v] mm around the origin, like rfa_create_sweep profiles, and Revit places each one perpendicular to the path at its own end. " +
            "The tool verifies which profile Revit actually put at the path start and, if Revit swapped them, recreates the form the right way round (reported in warnings). " +
            "Returns path start/end/length, the curve makeup Revit has at each end (startProfileCurves / endProfileCurves, e.g. \"4 Line\" or \"2 Arc\"), the placement evidence, " +
            "and the bounding box in mm as a self-check. Optionally assign a material and bind material/visible to existing family parameters.",
        inputSchema: {
            type: "object",
            properties: {
                path: {
                    type: "object",
                    description: "Single path curve in mm (family coordinates): {line: {start, end}} or {arc: {start, mid, end}}. Not an array.",
                    properties: {
                        line: { type: "object", properties: { start: { type: "array", items: { type: "number" } }, end: { type: "array", items: { type: "number" } } } },
                        arc: { type: "object", properties: { start: { type: "array", items: { type: "number" } }, mid: { type: "array", items: { type: "number" } }, end: { type: "array", items: { type: "number" } } } },
                    },
                },
                pathReferenceLineId: { type: "number", description: "Alternative to path: element id of ONE reference line; the swept blend follows it." },
                startProfile: { ...profileLoopSchema, description: "Closed loop at the path start, [u, v] mm around the origin." },
                endProfile: { ...profileLoopSchema, description: "Closed loop at the path end, [u, v] mm around the origin." },
                isSolid: { type: "boolean", description: "true = solid (default), false = void.", default: true },
                material: { type: "string", description: "Material name that already exists in the family document (solid only). Create it first with rfa_create_material if missing." },
                associate: {
                    type: "object",
                    description: "Bind properties to family parameters. Keys: material (material param), visible (yes/no param).",
                    additionalProperties: { type: "string" },
                },
            },
            required: ["startProfile", "endProfile"],
        },
    },
    {
        name: "rfa_create_material",
        description:
            "Create materials in the active family document. Forms and material parameters can only reference materials that already exist in the family file; this adds them. " +
            "Each item creates a blank material or duplicates an existing one (duplicateFrom), then applies the shading color [r, g, b] 0-255, transparency 0-100 and materialClass. " +
            "Existing names are skipped, or updated in place with updateExisting: true. " +
            "Returns created / updated / skipped / errors (values read back from Revit) and the sorted list of every material now in the family document.",
        inputSchema: {
            type: "object",
            properties: {
                materials: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            name: { type: "string", description: "Material name." },
                            color: {
                                type: "array",
                                items: { type: "integer", minimum: 0, maximum: 255 },
                                minItems: 3,
                                maxItems: 3,
                                description: "Shading color [r, g, b], each 0-255.",
                            },
                            transparency: { type: "integer", minimum: 0, maximum: 100, description: "Shading transparency 0-100." },
                            materialClass: { type: "string", description: "Material class, e.g. \"Metal\", \"Glass\", \"Wood\"." },
                            duplicateFrom: { type: "string", description: "Name of an existing material in the family document to duplicate instead of creating a blank one; the other fields are applied on top. The copy shares the source's appearance (render) asset, so editing that asset in Revit changes both; shading color, transparency and class stay independent." },
                            updateExisting: { type: "boolean", description: "When a material with this name already exists: false (default) = skip it; true = apply color/transparency/materialClass to it.", default: false },
                        },
                        required: ["name"],
                    },
                    description: "Materials to create.",
                },
            },
            required: ["materials"],
        },
    },
    {
        name: "rfa_set_form_visibility",
        description:
            "Set subcategory and visibility of family forms. Works on forms (extrusion, blend, sweep, revolution, swept blend) in the active family document. " +
            "subcategory assigns the forms to a subcategory of the family category, creating it when missing (unless createSubcategory: false); an empty string clears the assignment back to the family category. " +
            "subcategoryStyle sets the subcategory's line color, projection/cut line weights and material (the material must already exist in the family document; create it with rfa_create_material) — it modifies an existing subcategory too, which affects every element on it. " +
            "visibility sets the Family Element Visibility Settings: detail levels (coarse, medium, fine) and view directions (planRcp, frontBack, leftRight, whenCutInPlanRcp); fields not given keep the form's current value. " +
            "Each form is processed on its own; invalid combinations (e.g. void forms, or whenCutInPlanRcp on a category that does not support it) are reported per id in errors or warnings without aborting the others. " +
            "Returns the subcategory (name, id, created, style read back), updated forms with subcategory and visibility read back from Revit (when clearing, clearMethod names the API route that worked), subcategoryCleared (true only if at least one form was actually cleared), errors, the sorted available subcategories and warnings. Use rfa_get_document_info to find form ids.",
        inputSchema: {
            type: "object",
            properties: {
                elementIds: {
                    type: "array",
                    items: { type: "integer" },
                    description: "Element ids of forms in the family document (see forms in rfa_get_document_info).",
                },
                subcategory: {
                    type: "string",
                    description: "Subcategory of the family category to put the forms on. Created if missing (see createSubcategory). Empty string = clear, back to the family category itself.",
                },
                createSubcategory: {
                    type: "boolean",
                    description: "Create the subcategory when it does not exist (default true). When false, a missing name is an error listing the available subcategories.",
                    default: true,
                },
                subcategoryStyle: {
                    type: "object",
                    description: "Style applied to the subcategory (new or existing). Requires a non-empty subcategory.",
                    properties: {
                        lineColor: {
                            type: "array",
                            items: { type: "integer", minimum: 0, maximum: 255 },
                            minItems: 3,
                            maxItems: 3,
                            description: "Line color [r, g, b], each 0-255.",
                        },
                        projectionLineWeight: { type: "integer", minimum: 1, maximum: 16, description: "Projection line weight 1-16." },
                        cutLineWeight: { type: "integer", minimum: 1, maximum: 16, description: "Cut line weight 1-16 (only for cuttable categories)." },
                        material: { type: "string", description: "Name of a material that exists in the family document. Create it first with rfa_create_material if missing." },
                    },
                },
                visibility: {
                    type: "object",
                    description: "Family Element Visibility Settings. Give any subset; omitted fields keep the form's current value.",
                    properties: {
                        coarse: { type: "boolean", description: "Show at Coarse detail level." },
                        medium: { type: "boolean", description: "Show at Medium detail level." },
                        fine: { type: "boolean", description: "Show at Fine detail level." },
                        planRcp: { type: "boolean", description: "Show in Plan/RCP views." },
                        frontBack: { type: "boolean", description: "Show in Front/Back views." },
                        leftRight: { type: "boolean", description: "Show in Left/Right views." },
                        whenCutInPlanRcp: { type: "boolean", description: "Show when cut in Plan/RCP (only for categories that are cut in the symbol)." },
                    },
                },
            },
            required: ["elementIds"],
        },
    },
    {
        name: "rfa_place_nested_family",
        description:
            "Load and place a nested family in the active family. Source is exactly one of familyPath (absolute path of an .rfa to load into the active family document; reload/overwriteParameterValues control what happens when it is already loaded, " +
            "and an already-loaded family is reused with wasAlreadyLoaded: true) or familyName (a family already loaded in the family document; see nestedFamilies in rfa_get_document_info). The active family's own file cannot be nested into itself. " +
            "typeName picks the type (default: first by name; the error lists available types). Each item in instances is placed at locationMm [x, y, z] with an optional rotationDeg about the vertical axis through that point; " +
            "instances may be omitted to only load the family and/or bind parameters. " +
            "Supported placement types: OneLevelBased (hosted on the family's level whose elevation is at or below z), WorkPlaneBased that is not face-based, and ViewBased 2D families (detail items / annotations, placed in viewName or a plan view). " +
            "Face-based, wall/floor/ceiling-hosted, line-based, two-level and adaptive families are rejected per item with the placement type named. " +
            "associate maps NESTED parameter name -> HOST family parameter name (e.g. {\"Width\": \"Handle Width\", \"visible\": \"Show Handle\"}); each key is looked up on the instance first, then on the type (type parameters are bound once on the type and only to host type parameters); " +
            "the key \"visible\" is the instance's built-in Visible parameter. applyToExisting also binds existing instances of that type. Binding problems are reported in warnings naming both sides and never abort. " +
            "Returns family (name, id, category, placementType, wasAlreadyLoaded, reloaded), type, availableTypes, placed (id, locationMm and rotationDeg read back), associated, nestedParameters (editable instance / type parameter names of the nested family), errors (per instance index) and warnings. " +
            "Limitation: placed instances sit at fixed coordinates and are NOT constrained to reference planes, so they do not move when the host family flexes unless the nested family is driven through associated parameters.",
        inputSchema: {
            type: "object",
            properties: {
                familyPath: { type: "string", description: "Absolute path of the .rfa to load into the active family document. Give this or familyName, not both." },
                familyName: { type: "string", description: "Name of a family already loaded in the active family document. Give this or familyPath, not both." },
                reload: {
                    type: "boolean",
                    description: "With familyPath: when a family of that name is already loaded, reload it from the file. Default false (the loaded version is reused).",
                    default: false,
                },
                overwriteParameterValues: {
                    type: "boolean",
                    description: "With reload: overwrite the existing type parameter values with the file's. Default false.",
                    default: false,
                },
                typeName: { type: "string", description: "Type of the nested family to place. Default: the first type by name." },
                instances: {
                    type: "array",
                    description: "Instances to place. May be empty or omitted.",
                    items: {
                        type: "object",
                        properties: {
                            locationMm: { type: "array", items: { type: "number" }, minItems: 3, maxItems: 3, description: "[x, y, z] in mm, family coordinates." },
                            rotationDeg: { type: "number", description: "Rotation about the vertical Z axis through locationMm, degrees. Default 0." },
                        },
                        required: ["locationMm"],
                    },
                },
                viewName: { type: "string", description: "ViewBased (2D) families only: name of the view to place them in. Default: the active plan view, else the first floor plan." },
                associate: {
                    type: "object",
                    description: "NESTED parameter name -> HOST family parameter name. The host parameter must already exist (rfa_add_parameter) and have the same data type. Key \"visible\" = the instance's Visible parameter (bind to a yes/no host parameter).",
                    additionalProperties: { type: "string" },
                },
                applyToExisting: {
                    type: "boolean",
                    description: "Also apply associate to instances of this type that already exist in the family document. Default false.",
                    default: false,
                },
            },
        },
    },
    {
        name: "rfa_modify_parameter",
        description:
            "Rename or convert family parameters. Works on existing parameters of the active family document; nothing is deleted. " +
            "renameTo renames a family parameter (refused when the new name already exists; built-in and shared parameters cannot be renamed and Revit's message is reported); " +
            "formulas that referenced the old name are updated by Revit, and formulasNowReferencing lists the parameters whose formula now mentions the new name. " +
            "isInstance switches between instance and type (reported as unchanged when it already matches). " +
            "replaceWithShared replaces the parameter with a shared parameter looked up BY NAME (default: the parameter's own name) in sharedParameterFile or Revit's configured shared parameter file, " +
            "keeping its group and instance/type state (or isInstance when given); Revit re-points formulas and dimension labels to the new parameter. The shared parameter file is never modified. " +
            "renameTo and replaceWithShared cannot be combined. Each item runs in its own sub-transaction, so a failing item rolls back alone. " +
            "Returns modified (name, previousName, changes, formulasNowReferencing, guid, parameter), unchanged and errors.",
        inputSchema: {
            type: "object",
            properties: {
                sharedParameterFile: {
                    type: "string",
                    description: "Absolute path of a shared parameter .txt for replaceWithShared. Default: Revit's currently configured shared parameter file. Revit's setting is restored afterwards.",
                },
                parameters: {
                    type: "array",
                    items: {
                        type: "object",
                        properties: {
                            name: { type: "string", description: "Current name of the family parameter." },
                            renameTo: { type: "string", description: "New name. Plain family parameters only." },
                            isInstance: { type: "boolean", description: "true = instance parameter, false = type parameter." },
                            replaceWithShared: {
                                type: "object",
                                description: "Replace this parameter with a shared parameter from the shared parameter file.",
                                properties: {
                                    name: { type: "string", description: "Name of the shared definition. Default: the parameter's own name." },
                                    sharedGuid: { type: "string", description: "Optional GUID of the shared definition; validates the match and disambiguates same-named definitions." },
                                },
                            },
                        },
                        required: ["name"],
                    },
                },
            },
            required: ["parameters"],
        },
    },
    {
        name: "rfa_delete_parameter",
        description:
            "Delete family parameters from the active family. Defaults to a dry run (dryRun: true) that changes nothing and returns a usage report per name: " +
            "other parameters whose formula references it, element parameters associated to it (element id, kind, parameter), dimensions labelled with it (dimension id, view), " +
            "its own formula, isShared and isBuiltIn, plus wouldDelete. With dryRun: false it deletes only parameters that are not in use; " +
            "a parameter still referenced by a formula, an element association or a dimension label is refused unless force is true " +
            "(forced deletion makes Revit drop the referencing formulas, associations and labels; sideEffects lists them). " +
            "A parameter used only by another parameter in the same request is deleted once that one is gone. Built-in parameters are never removed. " +
            "Returns dryRun, deleted, refused (name, reason, usage), notFound, errors and reports.",
        inputSchema: {
            type: "object",
            properties: {
                names: {
                    type: "array",
                    items: { type: "string" },
                    description: "Names of the family parameters to delete.",
                },
                dryRun: {
                    type: "boolean",
                    description: "Only report usage and what would be deleted. Default true.",
                    default: true,
                },
                force: {
                    type: "boolean",
                    description: "Also delete parameters that are still in use. Default false.",
                    default: false,
                },
            },
            required: ["names"],
        },
    },
    {
        name: "rfa_create_connector",
        description:
            "Create MEP connectors on family forms. Each item places one pipe, duct, electrical, conduit or cable tray connector at the center of a planar face of an existing form (extrusion, blend, sweep, revolution, swept blend) in the active family document, so the family can connect to pipes, ducts or circuits in a project. " +
            "The face is chosen by faceNormal (its outward direction, matched within about 1 degree); when several faces share that normal, facePointMm picks the one whose plane is closest to the point (without it the outermost face is used) and a warning reports the choice. " +
            "If no planar face matches, the item's error lists the normals and origins (mm) of the form's planar faces so you can retry. " +
            "systemType is a member name of PipeSystemType (default Global), DuctSystemType (default Global) or ElectricalSystemType (default PowerBalanced), case-insensitive; an invalid name lists the valid ones. It does not apply to conduit and cable tray. " +
            "shape (duct only) is round (default), rectangular or oval. Size: diameterMm for round connectors (pipe, conduit, round duct); widthMm + heightMm for rectangular/oval duct and cable tray. " +
            "associate binds connector size parameters to existing length family parameters: keys diameter, radius, width, height (a connector may expose only one of diameter/radius; the warning says which). " +
            "flowDirection (in, out, bidirectional) is applied to pipe and duct connectors; for other domains it is ignored with a warning. " +
            "Each item runs in its own sub-transaction, so a failing item (e.g. a connector domain the family category does not accept; Revit's message and the category are reported) rolls back alone. " +
            "Returns createdCount, created (index, id, domain, systemType used, systemClassification read back, shape, hostElementId, faceNormal, faceOriginMm, directionVector, originMm, diameterMm or widthMm/heightMm read back, sizeParametersSet, associated, flowDirection), errors (index, error), warnings and familyCategory. " +
            "Use rfa_get_document_info to find form ids and list existing connectors.",
        inputSchema: {
            type: "object",
            properties: {
                connectors: {
                    type: "array",
                    description: "Connectors to create.",
                    items: {
                        type: "object",
                        properties: {
                            elementId: { type: "integer", description: "Element id of the form whose face hosts the connector (see forms in rfa_get_document_info)." },
                            faceNormal: {
                                type: "array",
                                items: { type: "number" },
                                minItems: 3,
                                maxItems: 3,
                                description: "Outward direction [x, y, z] of the planar face to use, e.g. [0, 0, 1] for the top face.",
                            },
                            facePointMm: {
                                type: "array",
                                items: { type: "number" },
                                minItems: 3,
                                maxItems: 3,
                                description: "Optional [x, y, z] in mm. When several faces share faceNormal, the face whose plane is closest to this point is used.",
                            },
                            domain: {
                                type: "string",
                                enum: ["pipe", "duct", "electrical", "conduit", "cableTray"],
                                description: "Connector domain.",
                            },
                            systemType: {
                                type: "string",
                                description: "Member name of PipeSystemType (e.g. SupplyHydronic, DomesticColdWater, Sanitary, Global), DuctSystemType (e.g. SupplyAir, ReturnAir, ExhaustAir, Global) or ElectricalSystemType (e.g. PowerBalanced, PowerUnBalanced, Data, FireAlarm). Not for conduit / cable tray.",
                            },
                            shape: {
                                type: "string",
                                enum: ["round", "rectangular", "oval"],
                                description: "Duct only. Default round.",
                            },
                            diameterMm: { type: "number", description: "Diameter in mm for round connectors (pipe, conduit, round duct)." },
                            widthMm: { type: "number", description: "Width in mm for rectangular/oval duct and cable tray." },
                            heightMm: { type: "number", description: "Height in mm for rectangular/oval duct and cable tray." },
                            associate: {
                                type: "object",
                                description: "Connector size parameter -> family parameter name, e.g. {\"diameter\": \"Inlet Diameter\"}. Keys: diameter, radius, width, height. The family parameter must already exist as a length parameter (rfa_add_parameter). Problems are reported in warnings naming both sides.",
                                additionalProperties: { type: "string" },
                            },
                            flowDirection: {
                                type: "string",
                                enum: ["in", "out", "bidirectional"],
                                description: "Flow direction (pipe and duct only).",
                            },
                        },
                        required: ["elementId", "faceNormal", "domain"],
                    },
                },
            },
            required: ["connectors"],
        },
    },
    {
        name: "rfa_list_constraints",
        description:
            "List dimensions and alignments in the active family. Read-only: opens no transaction and changes nothing. " +
            "Locked alignments are Dimension elements in the Revit API; each item is classified as linear, angular, radial, diameter, alignment, implicit or other, and classifiedBy says how. " +
            "implicit = Revit's automatic sketch dimensions (category Automatic Sketch Dimensions): unlabelled, created and re-created by Revit's solver (ids change between calls) to hold unconstrained line ends at their distance from nearby reference planes; " +
            "they are hidden by default (count in implicitHiddenCount) because they are not authored constraints, but they explain why a free line end moves with a plane. " +
            "Each item returns id, kind, view (owner view name; in family documents the owner is usually unreadable, so it falls back to the single view that shows the dimension; null when none or several), " +
            "shownInViews (names of every view that shows it, found by collecting dimensions per view; null when no view shows it — always the case for alignments and implicit dimensions, which no view collects), label (family parameter name or null), valueMm or angleDeg (null when not readable or for alignments), " +
            "segmentsMm for multi-segment dimensions, isLocked, areSegmentsEqual (EQ), and references (elementId, elementKind such as ReferencePlane, ReferenceLine, Extrusion, Blend, Sweep, Revolution, SweptBlend, SymbolicCurve, name for reference planes, referenceType, stableRepresentation). " +
            "A field that cannot be read is null instead of failing the call. Also returns total, counts by kind and labelledCount. " +
            "Use it before editing an existing family: find what a form or reference plane is constrained by, then rebuild with rfa_delete_elements and the rfa_create_* tools.",
        inputSchema: {
            type: "object",
            properties: {
                elementIds: {
                    type: "array",
                    items: { type: "integer" },
                    description: "Only constraints that reference at least one of these elements (forms, reference planes, lines).",
                },
                kinds: {
                    type: "array",
                    items: { type: "string", enum: ["dimension", "alignment"] },
                    description: "Subset to list. dimension = every non-alignment kind. Default both.",
                },
                includeUnlabelled: {
                    type: "boolean",
                    description: "Include dimensions without a parameter label (and alignments, which never have one). Default true.",
                    default: true,
                },
                includeImplicit: {
                    type: "boolean",
                    description: "Include Revit's automatic sketch dimensions (kind implicit). Default false: they are only counted in implicitHiddenCount.",
                    default: false,
                },
            },
        },
    },
    {
        name: "rfa_delete_elements",
        description:
            "Delete elements from the active family document. Targets forms, reference planes, reference lines, symbolic lines, dimensions and alignments, connectors, nested family instances. " +
            "Defaults to a dry run (dryRun: true): the delete is performed inside a transaction that is rolled back, so the report lists exactly what Revit would delete along with the requested elements (sketches, sketch planes, dimensions, alignments, hosted forms) and nothing changes. " +
            "Always refused, even with force: views, levels, families, type elements, materials, parameter elements, subcategory styles, sketches, reference planes that define the family origin, elements Revit cannot delete, and any request whose collateral would remove one of those. " +
            "With dryRun: false the same probe runs first; if the collateral contains anything significant (a labelled dimension, or a form, reference plane, reference line or symbolic line that was not requested and is not part of a deleted form's sketch, a connector, a nested instance) the whole call is refused unless force is true. " +
            "Unlabelled dimensions, alignments, sketches and sketch planes of requested elements are expected collateral and do not need force. " +
            "Returns dryRun, force, executed, deleted and requested (id, kind, name, label; dimensions/alignments add a compact constraint with id, kind, label, valueMm or angleDeg; deleted is empty on a dry run or refusal), " +
            "collateral (non-significant items carry only id, kind, name, label, significant and are capped at 40, with collateralTruncated giving the number omitted; significant items also carry constraint and significantReason), collateralCounts (kind → count over all collateral), " +
            "refused (id, reason), notFound, requiresForce, significantCollateral (ids only; details are in collateral), totalDeletedByRevit and warnings. " +
            "Use rfa_list_constraints and rfa_get_document_info to find ids first.",
        inputSchema: {
            type: "object",
            properties: {
                elementIds: {
                    type: "array",
                    items: { type: "integer" },
                    description: "Element ids to delete.",
                },
                dryRun: {
                    type: "boolean",
                    description: "Only report what would be deleted (probe and roll back). Default true.",
                    default: true,
                },
                force: {
                    type: "boolean",
                    description: "Delete even when the collateral includes significant elements. Never overrides the always-refused list. Default false.",
                    default: false,
                },
            },
            required: ["elementIds"],
        },
    },
    {
        name: "rfa_import_cad",
        description:
            "Import a CAD file into the active family document. Brings SAT, 3DM, DWG or DXF geometry into the family as an ImportInstance (non-parametric imported geometry that does not flex with family parameters), e.g. a Rhino Brep exported as SAT for a furniture family. " +
            "filePath must be an absolute path to an existing .sat / .3dm / .dwg / .dxf. SAT must contain Brep solids/surfaces: Rhino meshes cannot be exported to SAT and must be converted to Brep first (reduce the mesh before converting; a mesh-derived Brep is heavy). " +
            "units sets the source file units (default auto lets Revit guess; give it explicitly, e.g. centimeter for a Rhino model in cm). placement origin (default) maps the file origin to the family origin; center centres the geometry on it. " +
            "viewName picks the view used for the import; by default a non-perspective 3D view, else a floor plan. thisViewOnly defaults to false so 3D geometry becomes part of the family (true is refused for 3D views). " +
            "The import runs in one transaction that is rolled back on any failure (project document active, missing file, unsupported extension, Import returning false or no element). " +
            "Returns id, elementClass, category, format, unitsUsed, placement, view, boundingBoxMm {min, max}, sizeMm [x, y, z] — compare it with the expected size to verify units — geometry (solidCount, faceCount, meshCount, curveCount, solidVolumeM3) and warnings.",
        inputSchema: {
            type: "object",
            properties: {
                filePath: { type: "string", description: "Absolute path of the .sat / .3dm / .dwg / .dxf file to import." },
                units: {
                    type: "string",
                    enum: ["auto", "millimeter", "centimeter", "decimeter", "meter", "inch", "foot"],
                    description: "Units of the source file. Default auto (Revit decides). Specify it explicitly for SAT / 3DM.",
                    default: "auto",
                },
                placement: {
                    type: "string",
                    enum: ["origin", "center"],
                    description: "origin = file origin on the family origin (default); center = geometry centred on the family origin.",
                    default: "origin",
                },
                viewName: { type: "string", description: "Name of the family view to import into. Default: a non-perspective 3D view, else the first floor plan." },
                thisViewOnly: {
                    type: "boolean",
                    description: "Import into this view only (2D DWG/DXF in a plan or elevation). Default false; must stay false for 3D views and for geometry that should be part of the family.",
                    default: false,
                },
            },
            required: ["filePath"],
        },
    },
    {
        name: "rfa_cut_geometry",
        description:
            "Make void forms cut other geometry in the active family document (Revit's Modify > Cut Geometry). Voids created by the rfa_* tools do not cut anything on their own: neither the template host (the reference wall / ceiling / floor / roof of a hosted template) nor solid forms. " +
            "cuttingIds = the void forms. targetIds = elements to cut; omit it to try the template host elements (Walls, Ceilings, Floors, Roofs in the family file). " +
            "Observed on Revit 2027 (2026-11-30): void -> template host wall is REFUSED by the API with CutNotAppropriateForElements; the user must apply Modify > Cut Geometry (host first, then void) by hand in the family editor, after which the host's solid volume drops by the void's overlap — read it back with get_element_geometry (solid) to confirm. " +
            "Each pair is checked with SolidSolidCutUtils.CanElementCutElement; pairs Revit refuses are listed in errors with the CutFailureReason, existing cuts are reported as alreadyCut. remove: true removes existing cuts instead. " +
            "Runs in one transaction; nothing changes when no pair was added or removed. " +
            "Returns executed, pairs (cuttingId, targetId, action), volumes per target (volumeBeforeMm3, volumeAfterMm3, deltaMm3 — a negative delta confirms the cut), errors and warnings.",
        inputSchema: {
            type: "object",
            properties: {
                cuttingIds: {
                    type: "array",
                    items: { type: "integer" },
                    description: "Element ids of the void forms that cut (forms with isSolid: false in rfa_get_document_info).",
                },
                targetIds: {
                    type: "array",
                    items: { type: "integer" },
                    description: "Element ids to be cut. Omit to cut the template host elements (Walls, Ceilings, Floors, Roofs).",
                },
                remove: {
                    type: "boolean",
                    description: "Remove existing cuts between the given voids and targets instead of adding them. Default false.",
                    default: false,
                },
            },
            required: ["cuttingIds"],
        },
    },
];
