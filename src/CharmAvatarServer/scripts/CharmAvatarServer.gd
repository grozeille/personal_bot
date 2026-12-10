extends Control
## Orchestrateur du serveur avatar 3D « Muse Charm » (Godot 4.4) :
## - Écoute les commandes TCP JSON sur :9060 (multi-clients : TabletApp + LocalVoiceServer)
## - Rend l'avatar 3D personnalisable (Carapuce / Robot + accessoires + 14 états + lip-sync RMS)
## - Diffuse le flux plein cadre RGB (960x600 ou 1280x800 @ 60 FPS) en H.264 NVENC sur UDP :9061
## - Passe automatiquement à 10 FPS (5 FPS stream) en mode veille (sleep_mode) pour économiser le GPU.

const DEFAULT_CONTROL_PORT := 9060
const DEFAULT_VIDEO_PORT := 9061
const ACTIVE_MAX_FPS := 60
const SLEEP_MAX_FPS := 10
const SLEEP_STREAM_FPS := 5

var _tcp := AvatarControlServer.new()
var _streamer := NvencStreamer.new()
var _viewport: SubViewport
var _camera: Camera3D
var _rig: AvatarRig
var _preview_rect: TextureRect
var _hud_label: Label

var _control_port := DEFAULT_CONTROL_PORT
var _video_port := DEFAULT_VIDEO_PORT
var _stream_w := 960
var _stream_h := 600
var _stream_fps := 60
var _configured_ip := ""
var _stream_enabled := true
var _dump_path := ""
var _dumped := false

var _frame_count := 0
var _stream_accum := 0.0
var _hud_timer := 0.0
var _pc_render_ms := 0.0


func _ready() -> void:
	Engine.max_fps = ACTIVE_MAX_FPS
	# Indispensable sous Windows/Vulkan : évite tout bridage quand TabletApp passe devant Godot.
	DisplayServer.window_set_vsync_mode(DisplayServer.VSYNC_DISABLED)
	set_anchors_preset(Control.PRESET_FULL_RECT)
	_parse_cli_args()
	_build_scene()

	_tcp.message_received.connect(_on_tcp_message)
	_tcp.start(_control_port)

	if _stream_enabled and not _configured_ip.is_empty():
		_streamer.start(_configured_ip, _video_port, _stream_w, _stream_h, _stream_fps)

	print("CHARM-SERVER ready (TCP :%d, video=%dx%d@%d, stream=%s, target=%s:%d)" % [
		_control_port,
		_stream_w,
		_stream_h,
		_stream_fps,
		str(_stream_enabled),
		_configured_ip if not _configured_ip.is_empty() else "auto",
		_video_port,
	])


func _exit_tree() -> void:
	_streamer.stop()
	_tcp.stop()


func _parse_cli_args() -> void:
	var all_args: PackedStringArray = []
	all_args.append_array(OS.get_cmdline_args())
	all_args.append_array(OS.get_cmdline_user_args())
	for arg in all_args:
		if arg.begins_with("--port="):
			_control_port = maxi(1024, int(arg.substr("--port=".length())))
		elif arg.begins_with("--video-port="):
			_video_port = maxi(1024, int(arg.substr("--video-port=".length())))
		elif arg.begins_with("--tablet-ip="):
			_configured_ip = arg.substr("--tablet-ip=".length()).strip_edges()
		elif arg.begins_with("--width="):
			_stream_w = maxi(320, int(arg.substr("--width=".length()))) & ~1
		elif arg.begins_with("--height="):
			_stream_h = maxi(200, int(arg.substr("--height=".length()))) & ~1
		elif arg.begins_with("--fps="):
			_stream_fps = clampi(int(arg.substr("--fps=".length())), 5, 60)
		elif arg == "--no-stream":
			_stream_enabled = false
		elif arg.begins_with("--dump-frame="):
			_dump_path = arg.substr("--dump-frame=".length()).strip_edges()


func _build_scene() -> void:
	_viewport = SubViewport.new()
	_viewport.name = "AvatarViewport"
	_viewport.size = Vector2i(_stream_w, _stream_h)
	_viewport.render_target_update_mode = SubViewport.UPDATE_ALWAYS
	_viewport.msaa_3d = Viewport.MSAA_2X
	add_child(_viewport)

	_rig = AvatarRig.new()
	_rig.name = "AvatarRig"
	_viewport.add_child(_rig)

	_camera = Camera3D.new()
	_camera.name = "StudioCamera"
	_camera.fov = 36.0
	_camera.position = Vector3(0.0, 0.96, 2.55)
	_camera.current = true
	_viewport.add_child(_camera)
	_camera.look_at(Vector3(0.0, 0.72, 0.0), Vector3.UP)

	var bg := ColorRect.new()
	bg.color = Color.BLACK
	bg.set_anchors_preset(Control.PRESET_FULL_RECT)
	add_child(bg)

	_preview_rect = TextureRect.new()
	_preview_rect.set_anchors_preset(Control.PRESET_FULL_RECT)
	_preview_rect.expand_mode = TextureRect.EXPAND_IGNORE_SIZE
	_preview_rect.stretch_mode = TextureRect.STRETCH_KEEP_ASPECT_CENTERED
	_preview_rect.texture = _viewport.get_texture()
	add_child(_preview_rect)

	_hud_label = Label.new()
	_hud_label.position = Vector2(12, 10)
	_hud_label.add_theme_font_size_override("font_size", 14)
	_hud_label.add_theme_color_override("font_color", Color(0.80, 0.96, 1.0))
	_hud_label.add_theme_color_override("font_shadow_color", Color(0, 0, 0, 0.85))
	_hud_label.add_theme_constant_override("shadow_offset_x", 1)
	_hud_label.add_theme_constant_override("shadow_offset_y", 1)
	add_child(_hud_label)


func _on_tcp_message(msg: Dictionary, peer_ip: String, peer: StreamPeerTCP) -> void:
	var msg_type := str(msg.get("type", "")).strip_edges().to_lower()
	match msg_type:
		"hello":
			var ip := str(msg.get("video_ip", "")).strip_edges()
			if ip.is_empty():
				ip = peer_ip
			var port := int(msg.get("video_port", _video_port))
			var w := int(msg.get("width", _stream_w))
			var h := int(msg.get("height", _stream_h))
			var fps := int(msg.get("fps", _stream_fps))
			_configure_stream(ip, port, w, h, fps)
		"emotion":
			var em := str(msg.get("name", "neutral"))
			var dur := int(msg.get("duration_ms", 0))
			_rig.set_emotion(em, dur)
		"speech":
			var spk := bool(msg.get("speaking", false))
			var rms := float(msg.get("rms", 0.0))
			_rig.set_speech(spk, rms)
		"listening":
			_rig.set_listening(bool(msg.get("active", false)))
		"touch":
			var gesture := str(msg.get("gesture", "tap"))
			var x := float(msg.get("x", 0.5))
			var y := float(msg.get("y", 0.5))
			_rig.trigger_touch(gesture, x, y)
		"sensor":
			var ev := str(msg.get("event", ""))
			_rig.trigger_sensor(ev, msg)
			_apply_fps_budget()
		"customize":
			if msg.has("avatar"):
				_rig.set_avatar(str(msg.get("avatar", "")))
			if msg.has("outfit"):
				_rig.set_outfit(str(msg.get("outfit", "")))
			if msg.has("theme"):
				_rig.apply_theme(str(msg.get("theme", "")))
		"alert":
			var active := bool(msg.get("active", false))
			var kind := str(msg.get("kind", "reminder"))
			_rig.set_alert(active, kind)
		"sleep_mode":
			var sleeping := bool(msg.get("sleeping", false))
			_rig.set_sleep_mode(sleeping)
			_apply_fps_budget()
		"ping":
			pass
		_:
			_tcp.send_json(peer, {"type": "ack", "ok": false, "error": "unknown_type"})
			return

	_tcp.send_json(peer, {
		"type": "ack",
		"ok": true,
		"streaming": _streamer.is_active,
		"fps": Engine.max_fps,
		"avatar": _rig.current_avatar,
		"outfit": _rig.current_outfit,
		"theme": _rig.current_theme,
		"emotion": _rig.current_emotion,
		"sleeping": _rig.is_sleeping,
	})


func _configure_stream(ip: String, port: int, w: int, h: int, fps: int) -> void:
	_stream_w = clampi(w, 320, 1920) & ~1
	_stream_h = clampi(h, 200, 1200) & ~1
	_stream_fps = clampi(fps, 5, 60)
	_video_port = maxi(1024, port)
	_configured_ip = ip

	if _viewport.size != Vector2i(_stream_w, _stream_h):
		_viewport.size = Vector2i(_stream_w, _stream_h)

	if _stream_enabled and not _configured_ip.is_empty():
		_streamer.start(_configured_ip, _video_port, _stream_w, _stream_h, _stream_fps)


func _apply_fps_budget() -> void:
	if _rig.is_sleeping or _rig.face_down:
		Engine.max_fps = SLEEP_MAX_FPS
	else:
		Engine.max_fps = ACTIVE_MAX_FPS


func _unhandled_input(event: InputEvent) -> void:
	if event is InputEventKey:
		var k := event as InputEventKey
		if not k.pressed or k.echo:
			return
		match k.keycode:
			KEY_1: _rig.set_emotion("neutral")
			KEY_2: _rig.set_emotion("happy", 3000)
			KEY_3: _rig.set_emotion("love", 3000)
			KEY_4: _rig.set_emotion("laugh", 2500)
			KEY_5: _rig.set_emotion("thinking")
			KEY_6: _rig.trigger_sensor("shake", {"intensity": 1.8})
			KEY_7: _rig.trigger_sensor("power", {"plugged": true, "battery_pct": 85})
			KEY_8: _rig.set_alert(not _rig.alert_active, "reminder")
			KEY_9:
				_rig.set_sleep_mode(not _rig.is_sleeping)
				_apply_fps_budget()
			KEY_A:
				_rig.set_avatar("robot" if _rig.current_avatar == "squirtle" else "squirtle")
			KEY_O:
				var idx := AvatarRig.VALID_OUTFITS.find(_rig.current_outfit)
				_rig.set_outfit(AvatarRig.VALID_OUTFITS[(idx + 1) % AvatarRig.VALID_OUTFITS.size()])
			KEY_T:
				var idx := AvatarRig.VALID_THEMES.find(_rig.current_theme)
				_rig.apply_theme(AvatarRig.VALID_THEMES[(idx + 1) % AvatarRig.VALID_THEMES.size()])
			KEY_ESCAPE:
				get_tree().quit()


func _process(delta: float) -> void:
	var t0 := Time.get_ticks_usec()
	_tcp.poll()
	_frame_count += 1

	if not _dumped and not _dump_path.is_empty() and _frame_count >= 12:
		var dtex := _viewport.get_texture()
		if dtex != null:
			var dimg := dtex.get_image()
			if dimg != null:
				dimg.save_png(_dump_path)
				_dumped = true
				print("CHARM-DUMP saved -> %s" % _dump_path)

	if _streamer.is_active:
		var target_fps := SLEEP_STREAM_FPS if (_rig.is_sleeping or _rig.face_down) else _stream_fps
		var interval := 1.0 / float(maxi(1, target_fps))
		_stream_accum += delta
		if _stream_accum >= interval * 0.85:
			_stream_accum = 0.0
			var tex := _viewport.get_texture()
			if tex != null:
				var img := tex.get_image()
				if img != null:
					_streamer.push_image(img)

	var elapsed_ms := (Time.get_ticks_usec() - t0) / 1000.0
	_pc_render_ms = elapsed_ms if _pc_render_ms <= 0.0 else (_pc_render_ms * 0.85 + elapsed_ms * 0.15)

	_hud_timer += delta
	if _hud_timer >= 0.25:
		_hud_timer = 0.0
		var stream_txt := "NVENC -> %s:%d (%dx%d, %d f, %.1f ms)" % [
			_streamer.target_ip,
			_streamer.target_port,
			_streamer.stream_width,
			_streamer.stream_height,
			_streamer.frames_pushed,
			_pc_render_ms,
		] if _streamer.is_active else "Stream en attente (hello TCP :%d)" % _control_port
		_hud_label.text = (
			"Muse Charm Avatar Server — %d/%d FPS | TCP:%d (%d cli, %d msg)\n"
			+ "Avatar: %s | Tenue: %s | Thème: %s | État: %s%s\n"
			+ "%s | [A] Avatar [O] Tenue [T] Thème [1-9] États"
		) % [
			Engine.get_frames_per_second(),
			Engine.max_fps,
			_control_port,
			_tcp.client_count,
			_tcp.messages_received,
			_rig.current_avatar,
			_rig.current_outfit,
			_rig.current_theme,
			_rig.current_emotion,
			" [VEILLE]" if _rig.is_sleeping else "",
			stream_txt,
		]
