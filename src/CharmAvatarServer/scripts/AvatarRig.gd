class_name AvatarRig
extends Node3D
## Scène studio + système d'avatar 3D personnalisable (Carapuce + Robot Compagnon),
## accessoires modulaires, ambiance jour/nuit, 14 états émotionnels, lip-sync RMS et regard interactif.

const SQUIRTLE_TARGET_HEIGHT := 1.18
const PEDESTAL_TOP_Y := 0.08

const VALID_AVATARS := ["squirtle", "robot"]
const VALID_OUTFITS := ["none", "cap_red", "glasses", "crown", "headphones"]
const VALID_THEMES := ["auto_time", "morning", "day", "evening", "night"]

# État courant
var current_avatar := "squirtle"
var current_outfit := "none"
var current_theme := "auto_time"
var current_emotion := "neutral"
var is_speaking := false
var speech_rms := 0.0
var is_listening := false
var is_sleeping := false
var alert_active := false
var alert_kind := ""
var face_down := false
var orientation_angle := 0.0

# Nœuds principaux
var _world_env: WorldEnvironment
var _env: Environment
var _key_light: DirectionalLight3D
var _rim_light: OmniLight3D
var _fill_light: OmniLight3D
var _backdrop_mat: StandardMaterial3D
var _pedestal_ring_mat: StandardMaterial3D

var _avatar_pivot: Node3D
var _avatar_content: Node3D
var _head_anchor: Node3D
var _body_anchor: Node3D
var _accessory_holder: Node3D
var _fx_holder: Node3D

# Références spécifiques à l'avatar robot (pour expressions faciales directes)
var _robot_left_eye: MeshInstance3D = null
var _robot_right_eye: MeshInstance3D = null
var _robot_mouth: MeshInstance3D = null
var _robot_eye_mat: StandardMaterial3D = null
var _robot_head_node: Node3D = null

# Effets visuels par état
var _thinking_orbs: Node3D
var _love_hearts: Node3D
var _dizzy_stars: Node3D
var _sleep_zzz: Node3D
var _charging_sparks: Node3D
var _alert_beacon: Node3D
var _ambient_motes: Node3D

# Timers d'animation
var _time := 0.0
var _emotion_until := -1.0
var _base_emotion := "neutral"
var _gaze_target := Vector2.ZERO
var _gaze_current := Vector2.ZERO
var _gaze_decay := 0.0
var _shake_timer := 0.0
var _tickle_timer := 0.0
var _charge_timer := 0.0
var _blink_timer := 2.4
var _blink_progress := 0.0
var _smooth_rms := 0.0
var _theme_check_accum := 0.0


func _ready() -> void:
	_build_environment()
	_build_lighting()
	_build_studio()
	_build_avatar_rig()
	_build_fx_layers()
	set_avatar(current_avatar)
	set_outfit(current_outfit)
	apply_theme(current_theme)


func _build_environment() -> void:
	_env = Environment.new()
	_env.background_mode = Environment.BG_COLOR
	_env.background_color = Color(0.06, 0.09, 0.16)
	_env.ambient_light_source = Environment.AMBIENT_SOURCE_COLOR
	_env.ambient_light_color = Color(0.55, 0.68, 0.85)
	_env.ambient_light_energy = 0.55
	_env.tonemap_mode = Environment.TONE_MAPPER_FILMIC
	_env.glow_enabled = true
	_env.glow_intensity = 0.35
	_env.glow_bloom = 0.18
	_env.glow_blend_mode = Environment.GLOW_BLEND_MODE_SOFTLIGHT

	_world_env = WorldEnvironment.new()
	_world_env.name = "WorldEnvironment"
	_world_env.environment = _env
	add_child(_world_env)


func _build_lighting() -> void:
	_key_light = DirectionalLight3D.new()
	_key_light.name = "KeyLight"
	_key_light.light_color = Color(1.0, 0.97, 0.92)
	_key_light.light_energy = 1.65
	_key_light.shadow_enabled = true
	_key_light.shadow_bias = 0.02
	_key_light.position = Vector3(1.8, 2.8, 2.4)
	add_child(_key_light)
	_key_light.look_at(Vector3(0.0, 0.65, 0.0), Vector3.UP)

	_rim_light = OmniLight3D.new()
	_rim_light.name = "RimLight"
	_rim_light.light_color = Color(0.40, 0.84, 1.0)
	_rim_light.light_energy = 1.35
	_rim_light.omni_range = 6.0
	_rim_light.position = Vector3(-1.4, 1.5, -1.6)
	add_child(_rim_light)

	_fill_light = OmniLight3D.new()
	_fill_light.name = "FillLight"
	_fill_light.light_color = Color(0.92, 0.95, 1.0)
	_fill_light.light_energy = 0.65
	_fill_light.omni_range = 6.0
	_fill_light.position = Vector3(1.3, 0.9, 1.8)
	add_child(_fill_light)


func _build_studio() -> void:
	# Cyclorama arrière avec dégradé doux vertical
	var backdrop := MeshInstance3D.new()
	backdrop.name = "Backdrop"
	var quad := QuadMesh.new()
	quad.size = Vector2(9.0, 5.5)
	backdrop.mesh = quad
	backdrop.position = Vector3(0.0, 1.2, -2.2)
	_backdrop_mat = StandardMaterial3D.new()
	_backdrop_mat.shading_mode = BaseMaterial3D.SHADING_MODE_UNSHADED
	_backdrop_mat.albedo_texture = _make_gradient_texture(Color(0.08, 0.14, 0.24), Color(0.02, 0.04, 0.09))
	backdrop.material_override = _backdrop_mat
	add_child(backdrop)

	# Sol doux
	var floor_mesh := MeshInstance3D.new()
	floor_mesh.name = "StudioFloor"
	var plane := CylinderMesh.new()
	plane.top_radius = 4.5
	plane.bottom_radius = 4.5
	plane.height = 0.04
	floor_mesh.mesh = plane
	floor_mesh.position = Vector3(0.0, -0.02, 0.0)
	var floor_mat := StandardMaterial3D.new()
	floor_mat.albedo_color = Color(0.07, 0.10, 0.16)
	floor_mat.roughness = 0.72
	floor_mat.metallic = 0.12
	floor_mesh.material_override = floor_mat
	add_child(floor_mesh)

	# Socle central élégant
	var pedestal := MeshInstance3D.new()
	pedestal.name = "Pedestal"
	var cyl := CylinderMesh.new()
	cyl.top_radius = 0.56
	cyl.bottom_radius = 0.64
	cyl.height = PEDESTAL_TOP_Y
	cyl.radial_segments = 48
	pedestal.mesh = cyl
	pedestal.position = Vector3(0.0, PEDESTAL_TOP_Y * 0.5, 0.0)
	var ped_mat := StandardMaterial3D.new()
	ped_mat.albedo_color = Color(0.11, 0.16, 0.25)
	ped_mat.metallic = 0.35
	ped_mat.roughness = 0.28
	pedestal.material_override = ped_mat
	add_child(pedestal)

	# Anneau LED expressif autour du socle
	var ring := MeshInstance3D.new()
	ring.name = "PedestalRing"
	var torus := TorusMesh.new()
	torus.inner_radius = 0.55
	torus.outer_radius = 0.60
	torus.rings = 48
	ring.mesh = torus
	ring.position = Vector3(0.0, PEDESTAL_TOP_Y, 0.0)
	_pedestal_ring_mat = StandardMaterial3D.new()
	_pedestal_ring_mat.albedo_color = Color(0.28, 0.85, 1.0)
	_pedestal_ring_mat.emission_enabled = true
	_pedestal_ring_mat.emission = Color(0.20, 0.78, 1.0)
	_pedestal_ring_mat.emission_energy_multiplier = 1.6
	ring.material_override = _pedestal_ring_mat
	add_child(ring)

	# Particules ambiantes légères
	_ambient_motes = Node3D.new()
	_ambient_motes.name = "AmbientMotes"
	add_child(_ambient_motes)
	var mote_mat := _emissive_mat(Color(0.55, 0.88, 1.0), 0.9)
	for i in range(10):
		var m := MeshInstance3D.new()
		var sp := SphereMesh.new()
		sp.radius = 0.022
		sp.height = 0.044
		m.mesh = sp
		m.material_override = mote_mat
		var ang := float(i) * TAU / 10.0
		var r := 1.15 + float(i % 3) * 0.32
		m.position = Vector3(cos(ang) * r, 0.35 + float(i % 4) * 0.36, -0.6 + sin(ang) * 0.5)
		_ambient_motes.add_child(m)


func _build_avatar_rig() -> void:
	_avatar_pivot = Node3D.new()
	_avatar_pivot.name = "AvatarPivot"
	_avatar_pivot.position = Vector3(0.0, PEDESTAL_TOP_Y, 0.0)
	add_child(_avatar_pivot)

	_avatar_content = Node3D.new()
	_avatar_content.name = "AvatarContent"
	_avatar_pivot.add_child(_avatar_content)

	_head_anchor = Node3D.new()
	_head_anchor.name = "HeadAnchor"
	_head_anchor.position = Vector3(0.0, 1.10, 0.04)
	_avatar_pivot.add_child(_head_anchor)

	_body_anchor = Node3D.new()
	_body_anchor.name = "BodyAnchor"
	_body_anchor.position = Vector3(0.0, 0.60, 0.0)
	_avatar_pivot.add_child(_body_anchor)

	_accessory_holder = Node3D.new()
	_accessory_holder.name = "AccessoryHolder"
	_head_anchor.add_child(_accessory_holder)


func _build_fx_layers() -> void:
	_fx_holder = Node3D.new()
	_fx_holder.name = "FxHolder"
	_avatar_pivot.add_child(_fx_holder)

	# 1. Orbes de réflexion (thinking)
	_thinking_orbs = Node3D.new()
	_thinking_orbs.position = Vector3(0.0, 1.48, 0.0)
	_thinking_orbs.visible = false
	_fx_holder.add_child(_thinking_orbs)
	var orb_mat := _emissive_mat(Color(0.50, 0.85, 1.0), 1.8)
	for i in range(3):
		var orb := MeshInstance3D.new()
		var sp := SphereMesh.new()
		sp.radius = 0.045 + float(i) * 0.012
		sp.height = sp.radius * 2.0
		orb.mesh = sp
		orb.material_override = orb_mat
		var a := float(i) * TAU / 3.0
		orb.position = Vector3(cos(a) * 0.24, 0.0, sin(a) * 0.24)
		_thinking_orbs.add_child(orb)

	# 2. Cœurs roses flottants (love)
	_love_hearts = Node3D.new()
	_love_hearts.position = Vector3(0.0, 0.95, 0.0)
	_love_hearts.visible = false
	_fx_holder.add_child(_love_hearts)
	var heart_mat := _emissive_mat(Color(1.0, 0.35, 0.62), 1.7)
	for i in range(5):
		var h := _make_heart_node(heart_mat)
		var a := float(i) * TAU / 5.0
		h.position = Vector3(cos(a) * 0.45, float(i) * 0.14, sin(a) * 0.30)
		_love_hearts.add_child(h)

	# 3. Étoiles tournantes (dizzy)
	_dizzy_stars = Node3D.new()
	_dizzy_stars.position = Vector3(0.0, 1.42, 0.0)
	_dizzy_stars.visible = false
	_fx_holder.add_child(_dizzy_stars)
	var star_mat := _emissive_mat(Color(1.0, 0.88, 0.22), 2.0)
	for i in range(4):
		var st := MeshInstance3D.new()
		var bm := BoxMesh.new()
		bm.size = Vector3(0.08, 0.08, 0.08)
		st.mesh = bm
		st.rotation = Vector3(0.6, 0.8, 0.4)
		st.material_override = star_mat
		var a := float(i) * TAU / 4.0
		st.position = Vector3(cos(a) * 0.32, 0.0, sin(a) * 0.32)
		_dizzy_stars.add_child(st)

	# 4. Bulles Zzz (sleep)
	_sleep_zzz = Node3D.new()
	_sleep_zzz.position = Vector3(0.32, 1.15, 0.05)
	_sleep_zzz.visible = false
	_fx_holder.add_child(_sleep_zzz)
	var z_mat := _emissive_mat(Color(0.68, 0.78, 1.0), 1.4)
	for i in range(3):
		var z := MeshInstance3D.new()
		var sp := SphereMesh.new()
		sp.radius = 0.04 + float(i) * 0.018
		sp.height = sp.radius * 2.0
		z.mesh = sp
		z.material_override = z_mat
		z.position = Vector3(float(i) * 0.12, float(i) * 0.18, 0.0)
		_sleep_zzz.add_child(z)

	# 5. Étincelles vertes (charging)
	_charging_sparks = Node3D.new()
	_charging_sparks.position = Vector3(0.0, 0.2, 0.0)
	_charging_sparks.visible = false
	_fx_holder.add_child(_charging_sparks)
	var chg_mat := _emissive_mat(Color(0.25, 1.0, 0.45), 2.1)
	for i in range(6):
		var spk := MeshInstance3D.new()
		var cyl := CylinderMesh.new()
		cyl.top_radius = 0.014
		cyl.bottom_radius = 0.022
		cyl.height = 0.14
		spk.mesh = cyl
		spk.material_override = chg_mat
		var a := float(i) * TAU / 6.0
		spk.position = Vector3(cos(a) * 0.52, float(i % 3) * 0.32, sin(a) * 0.52)
		_charging_sparks.add_child(spk)

	# 6. Badge cloche lumineux (alert)
	_alert_beacon = Node3D.new()
	_alert_beacon.position = Vector3(0.52, 1.38, 0.15)
	_alert_beacon.visible = false
	_fx_holder.add_child(_alert_beacon)
	var bell_mat := _emissive_mat(Color(1.0, 0.76, 0.18), 2.0)
	var dome := MeshInstance3D.new()
	var dome_mesh := CylinderMesh.new()
	dome_mesh.top_radius = 0.05
	dome_mesh.bottom_radius = 0.11
	dome_mesh.height = 0.14
	dome.mesh = dome_mesh
	dome.material_override = bell_mat
	_alert_beacon.add_child(dome)
	var clapper := MeshInstance3D.new()
	var cl_mesh := SphereMesh.new()
	cl_mesh.radius = 0.032
	cl_mesh.height = 0.064
	clapper.mesh = cl_mesh
	clapper.position = Vector3(0.0, -0.085, 0.0)
	clapper.material_override = bell_mat
	_alert_beacon.add_child(clapper)


func set_avatar(avatar_name: String) -> void:
	var target := avatar_name.strip_edges().to_lower()
	if target.is_empty():
		return
	if target not in VALID_AVATARS:
		target = "squirtle"
	current_avatar = target

	for child in _avatar_content.get_children():
		child.queue_free()
	_robot_left_eye = null
	_robot_right_eye = null
	_robot_mouth = null
	_robot_eye_mat = null
	_robot_head_node = null

	if target == "robot":
		_build_robot_avatar()
		_head_anchor.position = Vector3(0.0, 1.15, 0.0)
	else:
		_load_squirtle_avatar()
		_head_anchor.position = Vector3(0.0, 1.12, 0.06)

	set_outfit(current_outfit)
	print("CHARM-AVATAR switched to: %s" % current_avatar)


func _load_squirtle_avatar() -> void:
	var scene: PackedScene = load("res://assets/avatars/squirtle.glb")
	if scene == null:
		push_warning("CHARM-AVATAR squirtle.glb introuvable, repli sur avatar robot.")
		_build_robot_avatar()
		return

	var instance: Node3D = scene.instantiate()
	_avatar_content.add_child(instance)

	var bounds := _compute_mesh_aabb(instance)
	var raw_h := maxf(0.001, bounds.size.y)
	var scale_factor := SQUIRTLE_TARGET_HEIGHT / raw_h
	instance.scale = Vector3.ONE * scale_factor

	var center_x := (bounds.position.x + bounds.size.x * 0.5) * scale_factor
	var center_z := (bounds.position.z + bounds.size.z * 0.5) * scale_factor
	var min_y := bounds.position.y * scale_factor
	instance.position = Vector3(-center_x, -min_y, -center_z)

	# IMPORTANT : les pistes Biped 3dsMax de squirtle.glb ont des échelles négatives (-1) qui déforment le mesh.
	# On arrête l'AnimationPlayer et on anime procéduralement sur _avatar_pivot.
	var ap := _find_animation_player(instance)
	if ap != null:
		ap.stop()


func _build_robot_avatar() -> void:
	var root := Node3D.new()
	root.name = "RobotCompanion"
	_avatar_content.add_child(root)

	var shell_mat := StandardMaterial3D.new()
	shell_mat.albedo_color = Color(0.93, 0.96, 1.0)
	shell_mat.roughness = 0.22
	shell_mat.metallic = 0.18

	var accent_mat := StandardMaterial3D.new()
	accent_mat.albedo_color = Color(0.18, 0.25, 0.36)
	accent_mat.roughness = 0.38
	accent_mat.metallic = 0.45

	var visor_mat := StandardMaterial3D.new()
	visor_mat.albedo_color = Color(0.03, 0.05, 0.09)
	visor_mat.roughness = 0.08
	visor_mat.metallic = 0.55

	_robot_eye_mat = _emissive_mat(Color(0.25, 0.92, 1.0), 2.4)

	# Corps ovoïde flottant
	var body := MeshInstance3D.new()
	var body_mesh := CapsuleMesh.new()
	body_mesh.radius = 0.28
	body_mesh.height = 0.66
	body.mesh = body_mesh
	body.material_override = shell_mat
	body.position = Vector3(0.0, 0.42, 0.0)
	root.add_child(body)

	# Badge poitrine lumineux
	var chest := MeshInstance3D.new()
	var chest_mesh := SphereMesh.new()
	chest_mesh.radius = 0.06
	chest_mesh.height = 0.12
	chest.mesh = chest_mesh
	chest.scale = Vector3(1.0, 1.0, 0.35)
	chest.position = Vector3(0.0, 0.46, 0.26)
	chest.material_override = _robot_eye_mat
	root.add_child(chest)

	# Bras flottants
	for side in [-1.0, 1.0]:
		var arm := MeshInstance3D.new()
		var arm_mesh := CapsuleMesh.new()
		arm_mesh.radius = 0.075
		arm_mesh.height = 0.34
		arm.mesh = arm_mesh
		arm.material_override = shell_mat
		arm.position = Vector3(side * 0.38, 0.46, 0.02)
		arm.rotation = Vector3(0.0, 0.0, -side * 0.22)
		root.add_child(arm)

	# Tête arrondie + écran facial expressif
	_robot_head_node = Node3D.new()
	_robot_head_node.name = "RobotHead"
	_robot_head_node.position = Vector3(0.0, 0.95, 0.0)
	root.add_child(_robot_head_node)

	var head := MeshInstance3D.new()
	var head_mesh := SphereMesh.new()
	head_mesh.radius = 0.32
	head_mesh.height = 0.54
	head.mesh = head_mesh
	head.material_override = shell_mat
	_robot_head_node.add_child(head)

	# Oreilles / antennes latérales
	for side in [-1.0, 1.0]:
		var ear := MeshInstance3D.new()
		var ear_mesh := CylinderMesh.new()
		ear_mesh.top_radius = 0.075
		ear_mesh.bottom_radius = 0.075
		ear_mesh.height = 0.06
		ear.mesh = ear_mesh
		ear.rotation = Vector3(0.0, 0.0, PI * 0.5)
		ear.position = Vector3(side * 0.32, 0.0, 0.0)
		ear.material_override = accent_mat
		_robot_head_node.add_child(ear)

	# Visière noire avant
	var visor := MeshInstance3D.new()
	var visor_mesh := SphereMesh.new()
	visor_mesh.radius = 0.265
	visor_mesh.height = 0.40
	visor.mesh = visor_mesh
	visor.scale = Vector3(1.0, 0.95, 0.55)
	visor.position = Vector3(0.0, -0.01, 0.17)
	visor.material_override = visor_mat
	_robot_head_node.add_child(visor)

	# Yeux lumineux expressifs
	var eye_mesh := CapsuleMesh.new()
	eye_mesh.radius = 0.042
	eye_mesh.height = 0.145
	_robot_left_eye = MeshInstance3D.new()
	_robot_left_eye.mesh = eye_mesh
	_robot_left_eye.material_override = _robot_eye_mat
	_robot_left_eye.position = Vector3(-0.095, 0.03, 0.305)
	_robot_head_node.add_child(_robot_left_eye)

	_robot_right_eye = MeshInstance3D.new()
	_robot_right_eye.mesh = eye_mesh
	_robot_right_eye.material_override = _robot_eye_mat
	_robot_right_eye.position = Vector3(0.095, 0.03, 0.305)
	_robot_head_node.add_child(_robot_right_eye)

	# Bouche lumineuse (lip-sync RMS)
	_robot_mouth = MeshInstance3D.new()
	var mouth_mesh := BoxMesh.new()
	mouth_mesh.size = Vector3(0.11, 0.028, 0.025)
	_robot_mouth.mesh = mouth_mesh
	_robot_mouth.material_override = _robot_eye_mat
	_robot_mouth.position = Vector3(0.0, -0.085, 0.305)
	_robot_head_node.add_child(_robot_mouth)


func set_outfit(outfit_name: String) -> void:
	var target := outfit_name.strip_edges().to_lower()
	if target.is_empty():
		return
	if target not in VALID_OUTFITS:
		target = "none"
	current_outfit = target

	for child in _accessory_holder.get_children():
		child.queue_free()

	match target:
		"cap_red":
			_build_cap_red()
		"glasses":
			_build_glasses()
		"crown":
			_build_crown()
		"headphones":
			_build_headphones()
		_:
			pass
	print("CHARM-OUTFIT set to: %s" % current_outfit)


func _build_cap_red() -> void:
	var red_mat := StandardMaterial3D.new()
	red_mat.albedo_color = Color(0.88, 0.14, 0.16)
	red_mat.roughness = 0.55

	var white_mat := StandardMaterial3D.new()
	white_mat.albedo_color = Color(0.96, 0.96, 0.98)
	white_mat.roughness = 0.45

	var dome := MeshInstance3D.new()
	var sp := SphereMesh.new()
	sp.radius = 0.25
	sp.height = 0.32
	dome.mesh = sp
	dome.material_override = red_mat
	dome.position = Vector3(0.0, 0.08, -0.02)
	_accessory_holder.add_child(dome)

	var brim := MeshInstance3D.new()
	var b := BoxMesh.new()
	b.size = Vector3(0.36, 0.032, 0.26)
	brim.mesh = b
	brim.material_override = red_mat
	brim.position = Vector3(0.0, 0.02, 0.20)
	brim.rotation = Vector3(0.14, 0.0, 0.0)
	_accessory_holder.add_child(brim)

	var badge := MeshInstance3D.new()
	var bm := CylinderMesh.new()
	bm.top_radius = 0.055
	bm.bottom_radius = 0.055
	bm.height = 0.02
	badge.mesh = bm
	badge.rotation = Vector3(PI * 0.5, 0.0, 0.0)
	badge.position = Vector3(0.0, 0.10, 0.22)
	badge.material_override = white_mat
	_accessory_holder.add_child(badge)


func _build_glasses() -> void:
	var frame_mat := StandardMaterial3D.new()
	frame_mat.albedo_color = Color(0.07, 0.07, 0.10)
	frame_mat.roughness = 0.18
	frame_mat.metallic = 0.55

	var lens_mat := StandardMaterial3D.new()
	lens_mat.albedo_color = Color(0.06, 0.16, 0.28, 0.78)
	lens_mat.transparency = BaseMaterial3D.TRANSPARENCY_ALPHA
	lens_mat.roughness = 0.08
	lens_mat.metallic = 0.75

	var y := -0.15
	var z := 0.27
	for side in [-1.0, 1.0]:
		var lens := MeshInstance3D.new()
		var lm := BoxMesh.new()
		lm.size = Vector3(0.17, 0.095, 0.022)
		lens.mesh = lm
		lens.material_override = lens_mat
		lens.position = Vector3(side * 0.115, y, z)
		_accessory_holder.add_child(lens)

		var rim := MeshInstance3D.new()
		var rm := BoxMesh.new()
		rm.size = Vector3(0.19, 0.11, 0.015)
		rim.mesh = rm
		rim.material_override = frame_mat
		rim.position = Vector3(side * 0.115, y, z - 0.008)
		_accessory_holder.add_child(rim)

	var bridge := MeshInstance3D.new()
	var br := BoxMesh.new()
	br.size = Vector3(0.08, 0.024, 0.02)
	bridge.mesh = br
	bridge.material_override = frame_mat
	bridge.position = Vector3(0.0, y + 0.015, z)
	_accessory_holder.add_child(bridge)


func _build_crown() -> void:
	var gold_mat := StandardMaterial3D.new()
	gold_mat.albedo_color = Color(1.0, 0.80, 0.18)
	gold_mat.metallic = 0.85
	gold_mat.roughness = 0.22
	gold_mat.emission_enabled = true
	gold_mat.emission = Color(0.55, 0.40, 0.05)
	gold_mat.emission_energy_multiplier = 0.35

	var jewel_mat := _emissive_mat(Color(1.0, 0.22, 0.35), 1.6)

	var band := MeshInstance3D.new()
	var cyl := CylinderMesh.new()
	cyl.top_radius = 0.19
	cyl.bottom_radius = 0.17
	cyl.height = 0.10
	band.mesh = cyl
	band.material_override = gold_mat
	band.position = Vector3(0.0, 0.16, 0.0)
	_accessory_holder.add_child(band)

	for i in range(5):
		var a := float(i) * TAU / 5.0
		var spike := MeshInstance3D.new()
		var cone := CylinderMesh.new()
		cone.top_radius = 0.008
		cone.bottom_radius = 0.042
		cone.height = 0.12
		spike.mesh = cone
		spike.material_override = gold_mat
		spike.position = Vector3(cos(a) * 0.16, 0.26, sin(a) * 0.16)
		_accessory_holder.add_child(spike)

		var jewel := MeshInstance3D.new()
		var sp := SphereMesh.new()
		sp.radius = 0.022
		sp.height = 0.044
		jewel.mesh = sp
		jewel.material_override = jewel_mat
		jewel.position = Vector3(cos(a) * 0.16, 0.32, sin(a) * 0.16)
		_accessory_holder.add_child(jewel)


func _build_headphones() -> void:
	var dark_mat := StandardMaterial3D.new()
	dark_mat.albedo_color = Color(0.14, 0.16, 0.22)
	dark_mat.roughness = 0.32
	dark_mat.metallic = 0.45

	var glow_mat := _emissive_mat(Color(0.25, 0.90, 1.0), 1.8)

	var arch := MeshInstance3D.new()
	var torus := TorusMesh.new()
	torus.inner_radius = 0.27
	torus.outer_radius = 0.31
	arch.mesh = torus
	arch.rotation = Vector3(PI * 0.5, 0.0, 0.0)
	arch.position = Vector3(0.0, -0.04, 0.0)
	arch.material_override = dark_mat
	_accessory_holder.add_child(arch)

	for side in [-1.0, 1.0]:
		var cup := MeshInstance3D.new()
		var cm := CylinderMesh.new()
		cm.top_radius = 0.105
		cm.bottom_radius = 0.105
		cm.height = 0.08
		cup.mesh = cm
		cup.rotation = Vector3(0.0, 0.0, PI * 0.5)
		cup.position = Vector3(side * 0.30, -0.14, 0.0)
		cup.material_override = dark_mat
		_accessory_holder.add_child(cup)

		var ring := MeshInstance3D.new()
		var rm := TorusMesh.new()
		rm.inner_radius = 0.068
		rm.outer_radius = 0.085
		ring.mesh = rm
		ring.rotation = Vector3(0.0, 0.0, PI * 0.5)
		ring.position = Vector3(side * 0.342, -0.14, 0.0)
		ring.material_override = glow_mat
		_accessory_holder.add_child(ring)


func apply_theme(theme_name: String) -> void:
	var t := theme_name.strip_edges().to_lower()
	if t.is_empty():
		return
	if t not in VALID_THEMES:
		t = "auto_time"
	current_theme = t

	var resolved := t
	if resolved == "auto_time":
		var hour := int(Time.get_datetime_dict_from_system().get("hour", 12))
		if hour >= 6 and hour < 11:
			resolved = "morning"
		elif hour >= 11 and hour < 18:
			resolved = "day"
		elif hour >= 18 and hour < 21:
			resolved = "evening"
		else:
			resolved = "night"

	match resolved:
		"morning":
			_env.background_color = Color(0.14, 0.18, 0.28)
			_backdrop_mat.albedo_texture = _make_gradient_texture(Color(0.28, 0.42, 0.62), Color(0.16, 0.18, 0.28))
			_key_light.light_color = Color(1.0, 0.94, 0.84)
			_key_light.light_energy = 1.75
			_rim_light.light_color = Color(1.0, 0.78, 0.55)
			_env.ambient_light_energy = 0.62
		"day":
			_env.background_color = Color(0.09, 0.16, 0.26)
			_backdrop_mat.albedo_texture = _make_gradient_texture(Color(0.16, 0.34, 0.55), Color(0.06, 0.12, 0.22))
			_key_light.light_color = Color(1.0, 0.99, 0.96)
			_key_light.light_energy = 1.80
			_rim_light.light_color = Color(0.45, 0.88, 1.0)
			_env.ambient_light_energy = 0.65
		"evening":
			_env.background_color = Color(0.12, 0.08, 0.18)
			_backdrop_mat.albedo_texture = _make_gradient_texture(Color(0.32, 0.18, 0.34), Color(0.08, 0.06, 0.14))
			_key_light.light_color = Color(1.0, 0.82, 0.68)
			_key_light.light_energy = 1.45
			_rim_light.light_color = Color(0.95, 0.48, 0.75)
			_env.ambient_light_energy = 0.48
		_: # night
			_env.background_color = Color(0.03, 0.05, 0.10)
			_backdrop_mat.albedo_texture = _make_gradient_texture(Color(0.06, 0.10, 0.22), Color(0.015, 0.025, 0.06))
			_key_light.light_color = Color(0.80, 0.88, 1.0)
			_key_light.light_energy = 1.15
			_rim_light.light_color = Color(0.32, 0.62, 1.0)
			_env.ambient_light_energy = 0.38


func set_emotion(emotion_name: String, duration_ms: int = 0) -> void:
	var mapped := _normalize_emotion(emotion_name)
	current_emotion = mapped
	if duration_ms > 0:
		_emotion_until = _time + float(duration_ms) / 1000.0
	else:
		_base_emotion = mapped
		_emotion_until = -1.0


func set_speech(speaking: bool, rms: float) -> void:
	is_speaking = speaking
	speech_rms = clampf(rms, 0.0, 1.0) if speaking else 0.0


func set_listening(active: bool) -> void:
	is_listening = active


func set_alert(active: bool, kind: String = "") -> void:
	alert_active = active
	alert_kind = kind


func set_sleep_mode(sleeping: bool) -> void:
	is_sleeping = sleeping
	if sleeping:
		current_emotion = "sleep"
		_emotion_until = -1.0
	elif current_emotion == "sleep":
		current_emotion = "neutral"
		_base_emotion = "neutral"


func trigger_touch(gesture: String, x: float, y: float) -> void:
	_gaze_target = Vector2(clampf((x - 0.5) * 2.0, -1.0, 1.0), clampf((0.5 - y) * 2.0, -1.0, 1.0))
	_gaze_decay = 2.6
	var g := gesture.strip_edges().to_lower()
	match g:
		"pet":
			set_emotion("love", 3200)
		"tickle":
			_tickle_timer = 1.2
			set_emotion("laugh", 2500)
		_:
			set_emotion("happy", 1400)


func trigger_sensor(event_name: String, msg: Dictionary) -> void:
	var ev := event_name.strip_edges().to_lower()
	match ev:
		"shake":
			_shake_timer = 2.6
			set_emotion("dizzy", 2800)
		"flip":
			face_down = bool(msg.get("face_down", false))
			set_sleep_mode(face_down)
		"orientation":
			orientation_angle = float(msg.get("angle", 0.0))
			if int(absf(orientation_angle)) == 180:
				set_emotion("shocked", 2000)
		"power":
			var plugged := bool(msg.get("plugged", false))
			var pct := int(msg.get("battery_pct", 100))
			if plugged:
				_charge_timer = 3.2
				set_emotion("charging", 3200)
			elif pct < 15:
				set_emotion("tired", 5000)


func _effective_state() -> String:
	if is_sleeping or face_down:
		return "sleep"
	if _shake_timer > 0.0:
		return "dizzy"
	if _charge_timer > 0.0:
		return "charging"
	if current_emotion == "confirm":
		return "confirm"
	if alert_active and not is_speaking and not is_listening:
		return "alert"
	if is_speaking:
		return "speaking"
	if is_listening and current_emotion == "neutral":
		return "listening"
	return current_emotion


func _process(delta: float) -> void:
	_time += delta
	_theme_check_accum += delta
	if current_theme == "auto_time" and _theme_check_accum >= 60.0:
		_theme_check_accum = 0.0
		apply_theme("auto_time")

	if _emotion_until > 0.0 and _time >= _emotion_until:
		_emotion_until = -1.0
		current_emotion = _base_emotion

	if _shake_timer > 0.0:
		_shake_timer = maxf(0.0, _shake_timer - delta)
	if _tickle_timer > 0.0:
		_tickle_timer = maxf(0.0, _tickle_timer - delta)
	if _charge_timer > 0.0:
		_charge_timer = maxf(0.0, _charge_timer - delta)

	if _gaze_decay > 0.0:
		_gaze_decay = maxf(0.0, _gaze_decay - delta)
	else:
		_gaze_target = _gaze_target.lerp(Vector2.ZERO, minf(1.0, delta * 2.0))
	_gaze_current = _gaze_current.lerp(_gaze_target, minf(1.0, delta * 6.5))

	_smooth_rms = lerpf(_smooth_rms, speech_rms if is_speaking else 0.0, minf(1.0, delta * 18.0))

	var state := _effective_state()
	_animate_avatar(state, delta)
	_animate_fx(state, delta)
	_animate_pedestal_ring(state)
	_animate_robot_face(state, delta)
	_animate_ambient_motes()


func _animate_avatar(state: String, _delta: float) -> void:
	var pos := Vector3(0.0, PEDESTAL_TOP_Y, 0.0)
	var rot := Vector3.ZERO
	var scl := Vector3.ONE

	# Micro-regard vivant + regard interactif
	var gaze_yaw := _gaze_current.x * 0.38
	var gaze_pitch := -_gaze_current.y * 0.22
	var breath := sin(_time * 2.2)

	match state:
		"neutral":
			pos.y += breath * 0.014
			scl = Vector3(1.0 + breath * 0.012, 1.0 - breath * 0.012, 1.0 + breath * 0.012)
			rot.y = sin(_time * 0.65) * 0.10 + gaze_yaw
			rot.x = gaze_pitch
		"listening":
			pos.y += sin(_time * 3.4) * 0.016
			pos.z += 0.07
			rot.x = 0.09 + gaze_pitch * 0.5
			rot.y = sin(_time * 1.4) * 0.06 + gaze_yaw
		"thinking":
			pos.y += sin(_time * 2.0) * 0.012
			rot.x = -0.14
			rot.z = 0.13 * sin(_time * 1.2)
			rot.y = 0.16 * sin(_time * 0.9)
		"speaking":
			var lip := maxf(_smooth_rms, 0.12 + 0.10 * absf(sin(_time * 14.0)))
			pos.y += lip * 0.055 + absf(sin(_time * 9.0)) * 0.018
			scl = Vector3(1.0 + lip * 0.07, 1.0 - lip * 0.05 + lip * 0.10, 1.0 + lip * 0.05)
			rot.y = sin(_time * 3.2) * 0.12 + gaze_yaw * 0.6
			rot.z = sin(_time * 5.2) * 0.05
		"happy":
			var hop := absf(sin(_time * 6.0))
			pos.y += hop * 0.10
			scl = Vector3(1.0 - hop * 0.04, 1.0 + hop * 0.06, 1.0 - hop * 0.04)
			rot.y = sin(_time * 3.5) * 0.20 + gaze_yaw
		"laugh":
			var hop := absf(sin(_time * 10.5))
			pos.y += hop * 0.13
			scl = Vector3(1.0 + (1.0 - hop) * 0.07, 1.0 + hop * 0.08, 1.0 + (1.0 - hop) * 0.07)
			rot.z = sin(_time * 14.0) * 0.12
			rot.y = sin(_time * 7.0) * 0.18
		"love":
			pos.y += sin(_time * 3.5) * 0.03 + 0.02
			rot.z = sin(_time * 3.2) * 0.10
			rot.y = gaze_yaw * 0.8 + sin(_time * 1.8) * 0.12
			scl = Vector3(1.03, 1.01, 1.03)
		"shocked":
			var jitter := sin(_time * 32.0) * 0.03
			pos.y += 0.06
			pos.z -= 0.08
			scl = Vector3(0.92, 1.14, 0.92)
			rot.x = -0.10
			rot.z = jitter
		"tired":
			var yawn := maxf(0.0, sin(_time * 1.1))
			pos.y -= 0.025
			rot.x = 0.14 - yawn * 0.12
			scl = Vector3(1.04 - yawn * 0.06, 0.94 + yawn * 0.10, 1.04)
		"sleep":
			var slow_b := sin(_time * 1.1)
			pos.y -= 0.04 + slow_b * 0.01
			rot.x = 0.24
			rot.z = 0.12
			scl = Vector3(1.03 + slow_b * 0.02, 0.93 - slow_b * 0.02, 1.03 + slow_b * 0.02)
		"dizzy":
			rot.y = _time * 6.5
			rot.z = sin(_time * 10.0) * 0.26
			rot.x = cos(_time * 8.0) * 0.18
			pos.x = sin(_time * 9.0) * 0.06
		"charging":
			var pulse := 0.5 + 0.5 * sin(_time * 8.0)
			pos.y += 0.04 + pulse * 0.05
			scl = Vector3(1.0 + pulse * 0.04, 1.0 + pulse * 0.06, 1.0 + pulse * 0.04)
			rot.y = sin(_time * 3.0) * 0.15
		"alert":
			var bounce := absf(sin(_time * 5.2))
			pos.y += bounce * 0.085
			rot.z = sin(_time * 5.2) * 0.08
			rot.y = sin(_time * 2.5) * 0.14
		"confirm":
			pos.y += sin(_time * 2.4) * 0.012
			pos.z += 0.05
			rot.x = 0.04
		_:
			pos.y += breath * 0.014

	if int(absf(orientation_angle)) == 180:
		rot.z += PI

	_avatar_pivot.position = pos
	_avatar_pivot.rotation = rot
	_avatar_pivot.scale = scl


func _animate_fx(state: String, _delta: float) -> void:
	_thinking_orbs.visible = (state == "thinking")
	if _thinking_orbs.visible:
		_thinking_orbs.rotation.y = _time * 2.4
		_thinking_orbs.position.y = 1.48 + sin(_time * 3.0) * 0.04

	_love_hearts.visible = (state == "love")
	if _love_hearts.visible:
		_love_hearts.rotation.y = _time * 1.1
		for i in range(_love_hearts.get_child_count()):
			var c: Node3D = _love_hearts.get_child(i)
			c.position.y = fmod(_time * 0.45 + float(i) * 0.22, 0.9)

	_dizzy_stars.visible = (state == "dizzy")
	if _dizzy_stars.visible:
		_dizzy_stars.rotation.y = -_time * 5.5
		_dizzy_stars.rotation.z = sin(_time * 4.0) * 0.15

	_sleep_zzz.visible = (state == "sleep")
	if _sleep_zzz.visible:
		for i in range(_sleep_zzz.get_child_count()):
			var c: Node3D = _sleep_zzz.get_child(i)
			var phase := fmod(_time * 0.35 + float(i) * 0.33, 1.0)
			c.position = Vector3(phase * 0.26, phase * 0.45, 0.0)
			var s := 0.6 + phase * 0.6
			c.scale = Vector3.ONE * s

	_charging_sparks.visible = (state == "charging")
	if _charging_sparks.visible:
		_charging_sparks.rotation.y = _time * 3.8
		for i in range(_charging_sparks.get_child_count()):
			var c: Node3D = _charging_sparks.get_child(i)
			c.position.y = fmod(_time * 1.2 + float(i) * 0.25, 1.2)

	_alert_beacon.visible = alert_active or (state == "alert")
	if _alert_beacon.visible:
		_alert_beacon.rotation.z = sin(_time * 10.0) * 0.26
		_alert_beacon.position.y = 1.38 + absf(sin(_time * 5.0)) * 0.06


func _animate_pedestal_ring(state: String) -> void:
	var color := Color(0.24, 0.80, 1.0)
	var energy := 1.4
	match state:
		"listening":
			color = Color(0.15, 0.95, 1.0)
			energy = 2.2 + 0.5 * sin(_time * 6.0)
		"thinking":
			color = Color(0.55, 0.65, 1.0)
			energy = 1.8 + 0.5 * sin(_time * 5.0)
		"speaking":
			color = Color(0.30, 0.92, 1.0)
			energy = 1.8 + _smooth_rms * 2.4
		"happy", "laugh":
			color = Color(1.0, 0.86, 0.28)
			energy = 2.0
		"love":
			color = Color(1.0, 0.38, 0.68)
			energy = 2.1
		"shocked":
			color = Color(1.0, 0.55, 0.22)
			energy = 2.5
		"tired":
			color = Color(0.65, 0.52, 0.35)
			energy = 0.8
		"sleep":
			color = Color(0.25, 0.32, 0.65)
			energy = 0.45 + 0.15 * sin(_time * 1.1)
		"dizzy":
			color = Color(1.0, 0.85, 0.20)
			energy = 2.2
		"charging":
			color = Color(0.22, 1.0, 0.45)
			energy = 2.3 + 0.7 * sin(_time * 8.0)
		"alert":
			color = Color(1.0, 0.72, 0.15)
			energy = 2.1 + 0.8 * absf(sin(_time * 5.5))
		"confirm":
			color = Color(0.35, 1.0, 0.68)
			energy = 1.9
	_pedestal_ring_mat.albedo_color = color
	_pedestal_ring_mat.emission = color
	_pedestal_ring_mat.emission_energy_multiplier = energy


func _animate_robot_face(state: String, delta: float) -> void:
	if _robot_left_eye == null or _robot_right_eye == null or _robot_mouth == null:
		return

	# Clignement naturel
	_blink_timer -= delta
	if _blink_timer <= 0.0:
		_blink_progress = 1.0
		_blink_timer = randf_range(2.6, 5.2)
	if _blink_progress > 0.0:
		_blink_progress = maxf(0.0, _blink_progress - delta * 6.5)

	var blink_scale := 1.0 - sin(_blink_progress * PI) * 0.90
	var eye_scale_y := blink_scale
	var eye_scale_x := 1.0
	var eye_color := Color(0.25, 0.92, 1.0)
	var mouth_scale := Vector3(1.0, 0.7, 1.0)

	match state:
		"sleep":
			eye_scale_y = 0.14
			eye_color = Color(0.45, 0.58, 0.95)
			mouth_scale = Vector3(0.55, 0.45, 1.0)
		"tired":
			eye_scale_y = 0.45
			eye_color = Color(0.85, 0.72, 0.40)
			mouth_scale = Vector3(0.75, 1.2 + maxf(0.0, sin(_time * 1.1)) * 1.4, 1.0)
		"happy", "laugh":
			eye_scale_y = 0.62
			eye_scale_x = 1.25
			eye_color = Color(1.0, 0.90, 0.30)
			mouth_scale = Vector3(1.5, 1.6 if state == "laugh" else 1.0, 1.0)
		"love":
			eye_scale_y = 0.85
			eye_scale_x = 1.2
			eye_color = Color(1.0, 0.38, 0.68)
			mouth_scale = Vector3(1.25, 0.9, 1.0)
		"shocked":
			eye_scale_y = 1.35
			eye_scale_x = 1.25
			eye_color = Color(1.0, 0.70, 0.25)
			mouth_scale = Vector3(0.85, 2.4, 1.0)
		"dizzy":
			eye_scale_y = 0.75 + 0.35 * sin(_time * 12.0)
			eye_color = Color(1.0, 0.88, 0.22)
		"charging":
			eye_color = Color(0.25, 1.0, 0.48)
			mouth_scale = Vector3(1.3, 1.1, 1.0)
		"speaking":
			var open_m := 0.8 + _smooth_rms * 3.6
			mouth_scale = Vector3(1.1 + _smooth_rms * 0.45, open_m, 1.0)
		"confirm":
			eye_color = Color(0.35, 1.0, 0.70)

	_robot_left_eye.scale = Vector3(eye_scale_x, maxf(0.08, eye_scale_y), 1.0)
	_robot_right_eye.scale = Vector3(eye_scale_x, maxf(0.08, eye_scale_y), 1.0)
	_robot_mouth.scale = mouth_scale
	if _robot_eye_mat != null:
		_robot_eye_mat.albedo_color = eye_color
		_robot_eye_mat.emission = eye_color


func _animate_ambient_motes() -> void:
	for i in range(_ambient_motes.get_child_count()):
		var m: Node3D = _ambient_motes.get_child(i)
		m.position.y += sin(_time * 0.8 + float(i)) * 0.0008


func _normalize_emotion(name: String) -> String:
	var n := name.strip_edges().to_lower()
	match n:
		"neutral", "listening", "thinking", "speaking", "happy", "laugh", "love", "shocked", "tired", "sleep", "dizzy", "charging", "alert", "confirm":
			return n
		"joy", "joyful", "wink":
			return "happy"
		"laughing":
			return "laugh"
		"surprised":
			return "shocked"
		"sleepy", "bored":
			return "tired"
		"asleep":
			return "sleep"
		"think", "busy":
			return "thinking"
		"dead", "mean", "angry":
			return "shocked"
		"question":
			return "confirm"
		_:
			return "neutral"


func _emissive_mat(col: Color, energy: float) -> StandardMaterial3D:
	var mat := StandardMaterial3D.new()
	mat.albedo_color = col
	mat.emission_enabled = true
	mat.emission = col
	mat.emission_energy_multiplier = energy
	mat.roughness = 0.25
	return mat


func _make_heart_node(mat: Material) -> Node3D:
	var root := Node3D.new()
	var s1 := MeshInstance3D.new()
	var sp := SphereMesh.new()
	sp.radius = 0.042
	sp.height = 0.084
	s1.mesh = sp
	s1.position = Vector3(-0.028, 0.02, 0.0)
	s1.material_override = mat
	root.add_child(s1)

	var s2 := MeshInstance3D.new()
	s2.mesh = sp
	s2.position = Vector3(0.028, 0.02, 0.0)
	s2.material_override = mat
	root.add_child(s2)

	var tip := MeshInstance3D.new()
	var cone := CylinderMesh.new()
	cone.top_radius = 0.062
	cone.bottom_radius = 0.005
	cone.height = 0.095
	tip.mesh = cone
	tip.position = Vector3(0.0, -0.032, 0.0)
	tip.material_override = mat
	root.add_child(tip)
	return root


func _make_gradient_texture(top_col: Color, bottom_col: Color) -> ImageTexture:
	var h := 64
	var img := Image.create(4, h, false, Image.FORMAT_RGBA8)
	for y in range(h):
		var t := float(y) / float(h - 1)
		var c := top_col.lerp(bottom_col, t)
		for x in range(4):
			img.set_pixel(x, y, c)
	return ImageTexture.create_from_image(img)


func _compute_mesh_aabb(root: Node3D) -> AABB:
	var has_bounds := false
	var combined := AABB()
	var stack: Array[Node] = [root]
	while not stack.is_empty():
		var n: Node = stack.pop_back()
		if n is MeshInstance3D:
			var mi := n as MeshInstance3D
			var aabb := mi.get_aabb()
			if aabb.size.length() > 0.0:
				var xf := root.global_transform.affine_inverse() * mi.global_transform
				var transformed := xf * aabb
				if not has_bounds:
					combined = transformed
					has_bounds = true
				else:
					combined = combined.merge(transformed)
		for child in n.get_children():
			stack.append(child)
	if not has_bounds:
		return AABB(Vector3(-21.27, 0.09, -35.09), Vector3(42.53, 53.14, 54.21))
	return combined


func _find_animation_player(node: Node) -> AnimationPlayer:
	if node is AnimationPlayer:
		return node as AnimationPlayer
	for child in node.get_children():
		var found := _find_animation_player(child)
		if found != null:
			return found
	return null
