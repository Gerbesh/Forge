extends SceneTree
# Loaded only into the isolated copy by frame.py.

var clinic: Node
var world: Node
var output := OS.get_environment("HEALIT_QA_DIR")


func _initialize() -> void:
	_run.call_deferred()


func _run() -> void:
	var result := 1
	if not output.is_empty() and OS.get_environment("HEALIT_SKIP_TITLE") == "1":
		var size := preload("res://game/tests/qa_window.gd").configure(root)
		clinic = load("res://game/Clinic.tscn").instantiate()
		root.add_child(clinic)
		for child in clinic.get_children():
			if child.has_method("DebugPeople"):
				world = child
				break
		if world and clinic.Booted and await _capture(size):
			result = 0
		print("Forge: releasing clinic")
		clinic.queue_free()
		# Let the audio thread release the UI samples before Godot shuts down.
		await create_timer(0.5).timeout
	if result != 0:
		push_error("No confirmed selection in the paused starter clinic")
	print("Forge: leaving test with status ", result)
	quit(result)


func _stamp() -> Dictionary:
	return {
		"sim_second": clinic.DebugSimSecond,
		"revision": clinic.DebugWorldRevision(),
		"world_sha256": clinic.DebugWorldHash(),
		"speed": clinic.DebugSpeed,
	}


func _frames(count: int) -> void:
	for i in count:
		await process_frame
	await RenderingServer.frame_post_draw


func _capture(size: Vector2i) -> bool:
	if clinic.DebugSpeed != 0:
		for pressed in [true, false]:
			var space := InputEventKey.new()
			space.keycode = KEY_SPACE
			space.physical_keycode = KEY_SPACE
			space.pressed = pressed
			root.push_input(space)
	await _frames(8)
	if clinic.DebugSpeed != 0:
		push_error("Pause failed")
		return false
	var paused := _stamp()
	for person in world.DebugPeople():
		if person.kind != "Staff" or person.lying or person.id <= 0:
			continue
		world.DebugFocus(person.body, 7.0)
		await _frames(10)
		var point := root.get_camera_3d().unproject_position(person.head)
		# Godot's camera uses viewport units. Sample an actual PNG pixel at its centre.
		var transform := root.get_final_transform()
		var pixel := Vector2i((transform * point).floor())
		if not Rect2i(Vector2i.ZERO, size).has_point(pixel):
			continue
		point = transform.affine_inverse() * (Vector2(pixel) + Vector2(0.5, 0.5))
		var motion := InputEventMouseMotion.new()
		motion.position = point
		motion.global_position = point
		root.push_input(motion, true)
		await _frames(8)
		if world.OutlineOf(person.kind, person.id) != "Hovered":
			continue
		return await _select(person, point, pixel, size, paused)
	push_error("No staff hover matched the projected person")
	return false


func _select(
	person: Dictionary, point: Vector2, pixel: Vector2i, size: Vector2i, paused: Dictionary
) -> bool:
	var before := _stamp()
	var hover := root.get_texture().get_image()
	for pressed in [true, false]:
		var click := InputEventMouseButton.new()
		click.button_index = MOUSE_BUTTON_LEFT
		click.position = point
		click.global_position = point
		click.pressed = pressed
		root.push_input(click, true)
		await process_frame
	await _frames(20)
	var selected: String = world.OutlineOf(person.kind, person.id)
	var image := root.get_texture().get_image()
	var native := DisplayServer.window_get_size(root.get_window_id())
	var after := _stamp()
	if paused != before or before != after:
		push_error("World changed during pick: %s / %s / %s" % [paused, before, after])
		return false
	if (
		selected != "Selected"
		or not world.PersonOutlineShown
		or world.SelectedPersonKind != person.kind
	):
		push_error("Click missed %s %d" % [person.kind, person.id])
		return false
	if size != native or size != root.size or image.get_size() != size or hover.get_size() != size:
		push_error("Expected %s, got window %s / frame %s" % [size, native, image.get_size()])
		return false
	if (
		hover.save_png(output.path_join("hover.png")) != OK
		or image.save_png(output.path_join("selected.png")) != OK
	):
		return false
	var data := {
		"schema": "forge.heal-frame.v1",
		"game_version": ProjectSettings.get_setting("application/config/version"),
		"godot": Engine.get_version_info().string,
		"window": [native.x, native.y],
		"resolution": [image.get_width(), image.get_height()],
		"coverage": "single-pick",
		"pixel_frame": "hover.png",
		"pixel": [pixel.x, pixel.y],
		"entity": {"kind": person.kind, "id": str(person.id)},
		"hover":
		{
			"outline": "Hovered",
			"stamp": before,
			"sha256": FileAccess.get_sha256(output.path_join("hover.png"))
		},
		"selected":
		{
			"outline": selected,
			"stamp": after,
			"sha256": FileAccess.get_sha256(output.path_join("selected.png"))
		},
	}
	var file := FileAccess.open(output.path_join("frame.json"), FileAccess.WRITE)
	if not file:
		return false
	file.store_line(JSON.stringify(data, "  "))
	file.close()
	return true
