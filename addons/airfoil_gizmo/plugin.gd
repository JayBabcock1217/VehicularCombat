@tool
extends EditorPlugin
## Editor plugin for vehicle components.
##
## The airfoil corner-handling gizmo has been REMOVED: the Airfoil component's
## four corners are now plain Marker3D child nodes (Corner0..Corner3), which are
## visible in the Scene Tree and 3D viewport and can be selected + dragged with
## the native Transform tool. Their positions are saved in the .tscn. No custom
## gizmo is needed, so there is no _AirfoilGizmoPlugin class here anymore.
##
## What remains: a "Mirror & Duplicate" button for every vehicle component
## (JetEngine, Airfoil, Gun, LandingGear, ...). Clicking it duplicates the
## selected component and mirrors it to the other side of the aircraft's
## centerline (Z -> -Z), so you can build one wing or one engine and one-click
## the other side into existence.
##
## Why a GDScript editor plugin (and not C#): the GodotSharp build used by this
## project does not expose the editor API (EditorPlugin), so the only way to
## add an Inspector button is a GDScript EditorPlugin.

var _mirror_button: Button
var _refresh_button: Button


func _enter_tree() -> void:
	# "Mirror & Duplicate" button. This build only exposes
	# add_control_to_bottom_panel (no make_bottom_panel / dock APIs), so the
	# button docks at the bottom of the 3D viewport. If it isn't visible, look
	# for the "Mirror" entry in the 3D viewport's panel toggles (the toolbar at
	# the bottom of the viewport) and enable it.
	_mirror_button = Button.new()
	_mirror_button.text = "Mirror & Duplicate to Other Side"
	_mirror_button.tooltip_text = "Duplicate the selected vehicle component and mirror it across the aircraft centerline (Z -> -Z). Works on any component: engine, wing, gun, gear, ... Enable the 'Mirror' panel toggle in the 3D viewport if this button is hidden."
	_mirror_button.pressed.connect(_on_mirror_pressed)
	_refresh_button = Button.new()
	_refresh_button.text = "Refresh Component Visuals"
	_refresh_button.tooltip_text = "Remove runtime-created visual nodes and rebuild every vehicle component's visuals from its current configured stats (plates, engines, radars, gear, ...)."
	_refresh_button.pressed.connect(_on_refresh_pressed)
	add_control_to_bottom_panel(_refresh_button, "Refresh")
	add_control_to_bottom_panel(_mirror_button, "Mirror")
	print("[airfoil_gizmo] Mirror & Duplicate button registered (3D viewport bottom panel 'Mirror').")


func _exit_tree() -> void:
	if _mirror_button != null:
		remove_control_from_bottom_panel(_mirror_button)
		_mirror_button.queue_free()
		_mirror_button = null
	if _refresh_button != null:
		remove_control_from_bottom_panel(_refresh_button)
		_refresh_button.queue_free()
		_refresh_button = null


func _on_refresh_pressed() -> void:
	var scene_root := EditorInterface.get_edited_scene_root()
	if scene_root == null:
		push_warning("Refresh visuals: no scene is open.")
		return
	var count := _refresh_subtree(scene_root)
	push_warning("Refreshed visuals for %d component(s)." % count)


func _refresh_subtree(node: Node) -> int:
	var count := 0
	if node.has_method("IsVehicleComponent"):
		node.call("RefreshVisuals")
		count += 1
	for child in node.get_children():
		count += _refresh_subtree(child)
	return count


func _on_mirror_pressed() -> void:
	# The currently selected node in the scene tree / viewport.
	var node: Node = EditorInterface.get_edited_scene_root()
	var sel := EditorInterface.get_selection()
	if sel != null and not sel.get_selected_nodes().is_empty():
		node = sel.get_selected_nodes()[0]
	if node == null:
		return
	if not _is_vehicle_component(node):
		push_warning("Mirror: the selected node is not a vehicle component.")
		return
	_mirror_component(node)


## True if the node is the C# VehicleComponent or a subclass of it.
## C# inheritance is NOT exposed via Script.base_script (a GDScript-only
## property — accessing it on a CSharpScript throws), so we detect components
## through the marker method VehicleComponent.IsVehicleComponent(), which every
## component subclass inherits. Adding a new component kind needs no change here.
func _is_vehicle_component(node: Node) -> bool:
	if node == null:
		return false
	return node.has_method("IsVehicleComponent")


## Duplicate `node` and mirror it to the other side of the aircraft centerline.
## The copy is added as a sibling (same parent) so it mirrors in the same space.
## The whole operation is one undoable action.
func _mirror_component(node: Node3D) -> void:
	var parent := node.get_parent()
	if parent == null:
		return

	var copy := node.duplicate()
	copy.name = _unique_name(parent, node.name + "_mirror")
	# Mirror across the Z axis in the parent's space: flip Z position and the
	# Z basis column (the right-handed basis stays orthonormal).
	copy.position = Vector3(node.position.x, node.position.y, -node.position.z)
	var b := node.basis
	b.z = -b.z
	copy.basis = b

	# A node added with add_child() is NOT shown in the Scene Tree dock and NOT
	# saved to disk unless its `owner` is the edited scene root (see Godot's
	# "Running code in the editor" docs + the built-in Create Node / scene-paint
	# plugins, which both call set_owner). This is why the mirror copy was
	# invisible and didn't persist.
	var scene_root := EditorInterface.get_edited_scene_root()
	if scene_root != null:
		copy.owner = scene_root

	# Undoable. The do-METHODs perform the add + ownership (they run at
	# commit_action), so the node is added exactly once and the action marks the
	# scene dirty so it is written on save. add_*_reference keeps the copy alive
	# for undo/redo.
	var ur := get_undo_redo()
	if ur == null:
		parent.add_child(copy)
		return
	ur.create_action("Mirror & Duplicate %s" % node.name)
	ur.add_do_method(parent, "add_child", copy)
	if scene_root != null:
		ur.add_do_method(copy, "set_owner", scene_root)
	ur.add_do_reference(copy)
	ur.add_undo_method(copy, "queue_free")
	ur.add_undo_reference(copy)
	ur.commit_action()

	# The copy carries the same script; if it's an Airfoil, make sure it has
	# its corner children (duplicate() already copies them, but guard anyway).
	if _has_script(copy, "Airfoil.cs"):
		_ensure_corners(copy)

	push_warning("Mirrored '%s' -> '%s' (other side)." % [node.name, copy.name])


## Pick a name that doesn't collide with an existing sibling.
func _unique_name(parent: Node, base_name: String) -> String:
	if parent.get_node_or_null(base_name) == null:
		return base_name
	var i := 2
	while parent.get_node_or_null(base_name + "_%d" % i) != null:
		i += 1
	return base_name + "_%d" % i


func _has_script(node: Node, script_suffix: String) -> bool:
	var s: Script = node.get_script()
	if s == null:
		return false
	return s.resource_path.ends_with(script_suffix)


## Make sure an Airfoil has its four corner children (idempotent). duplicate()
## already copies them, but this guards a component that was placed without them.
## Creates the same small sphere dots Airfoil.EnsureCorners() creates (C#), so
## they are visible + draggable in the viewport.
func _ensure_corners(node: Node3D) -> void:
	var scene_root := EditorInterface.get_edited_scene_root()
	for i in 4:
		var cn := node.get_node_or_null("Corner%d" % i)
		if cn == null:
			var dot := MeshInstance3D.new()
			dot.name = "Corner%d" % i
			dot.position = _corner_default(i)
			var sm := SphereMesh.new()
			sm.radius = 0.12
			sm.height = 0.24
			dot.mesh = sm
			var mat := StandardMaterial3D.new()
			mat.albedo_color = Color(0.2, 0.9, 1.0, 0.5)
			mat.roughness = 0.4
			mat.transparency = BaseMaterial3D.TRANSPARENCY_ALPHA
			dot.material_override = mat
			node.add_child(dot)
			cn = dot
		# The viewport resolves a clicked mesh to the nearest ancestor owned by
		# the edited scene; an ownerless runtime node would select the Airfoil
		# instead of the corner.
		if scene_root != null and cn.owner != scene_root:
			cn.owner = scene_root


## Default corner positions (m), matching Airfoil.C# CornerDefaults:
##   C0 = LE inboard, C1 = TE inboard, C2 = TE outboard, C3 = LE outboard
func _corner_default(i: int) -> Vector3:
	match i:
		0: return Vector3(0, 0, 0)
		1: return Vector3(4, 0, 0)
		2: return Vector3(4, 0, 4)
		_: return Vector3(0, 0, 4)
