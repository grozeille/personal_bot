class_name NvencStreamer
extends RefCounted
## Diffuse la vue 3D plein cadre (960x600 ou 1280x800 RGB) en H.264 NVENC ultra-basse latence sur UDP :9061.

var _pipe_stdio: FileAccess = null
var _pipe_stderr: FileAccess = null
var _pid: int = -1
var _target_ip := ""
var _target_port := 9061
var _stream_w := 960
var _stream_h := 600
var _stream_fps := 60
var _ffmpeg_path := ""
var _frames_pushed: int = 0
var _active := false

var is_active: bool:
	get: return _active

var target_ip: String:
	get: return _target_ip

var target_port: int:
	get: return _target_port

var stream_width: int:
	get: return _stream_w

var stream_height: int:
	get: return _stream_h

var stream_fps: int:
	get: return _stream_fps

var frames_pushed: int:
	get: return _frames_pushed


func find_ffmpeg() -> String:
	if not _ffmpeg_path.is_empty() and FileAccess.file_exists(_ffmpeg_path):
		return _ffmpeg_path

	var candidates: PackedStringArray = []
	var local_app := OS.get_environment("LOCALAPPDATA")
	if not local_app.is_empty():
		candidates.append(local_app.path_join("Microsoft/WinGet/Links/ffmpeg.exe"))
	var user_profile := OS.get_environment("USERPROFILE")
	if not user_profile.is_empty():
		candidates.append(user_profile.path_join("bin/ffmpeg.exe"))
	candidates.append("C:/ffmpeg/bin/ffmpeg.exe")

	for path in candidates:
		if FileAccess.file_exists(path):
			_ffmpeg_path = path
			return _ffmpeg_path

	var out: Array = []
	if OS.execute("where", PackedStringArray(["ffmpeg"]), out, false) == 0 and out.size() > 0:
		var lines: PackedStringArray = str(out[0]).strip_edges().split("\n")
		if lines.size() > 0:
			var found := lines[0].strip_edges()
			if not found.is_empty() and FileAccess.file_exists(found):
				_ffmpeg_path = found
				return _ffmpeg_path
	return ""


func matches_config(ip: String, port: int, width: int, height: int, fps: int) -> bool:
	return _active and _target_ip == ip and _target_port == port and _stream_w == width and _stream_h == height and _stream_fps == fps


func start(ip: String, port: int = 9061, width: int = 960, height: int = 600, fps: int = 60) -> bool:
	var w := maxi(320, width) & ~1
	var h := maxi(200, height) & ~1
	var target_fps := clampi(fps, 5, 60)
	if matches_config(ip, port, w, h, target_fps):
		return true

	stop()
	var ffmpeg := find_ffmpeg()
	if ffmpeg.is_empty():
		push_warning("CHARM-STREAM ffmpeg introuvable : streaming H.264 désactivé.")
		return false

	_target_ip = ip
	_target_port = port
	_stream_w = w
	_stream_h = h
	_stream_fps = target_fps
	var udp_url := "udp://%s:%d?pkt_size=1316" % [ip, port]
	var bitrate := "5M" if (w * h >= 1280 * 800) else "4M"
	var args := PackedStringArray([
		"-nostats",
		"-loglevel", "error",
		"-fflags", "+nobuffer",
		"-flags", "+low_delay",
		"-f", "rawvideo",
		"-pix_fmt", "rgb24",
		"-s", "%dx%d" % [_stream_w, _stream_h],
		"-r", str(_stream_fps),
		"-i", "pipe:0",
		"-vf", "scale=out_color_matrix=bt709:out_range=tv,format=nv12",
		"-colorspace", "bt709",
		"-color_primaries", "bt709",
		"-color_trc", "bt709",
		"-color_range", "tv",
		"-c:v", "h264_nvenc",
		"-preset", "p1",
		"-tune", "ull",
		"-zerolatency", "1",
		"-delay", "0",
		"-rc", "cbr",
		"-b:v", bitrate,
		"-maxrate", bitrate,
		"-bufsize", "1M",
		"-g", "30",
		"-bf", "0",
		"-forced-idr", "1",
		"-profile:v", "main",
		"-muxdelay", "0",
		"-muxpreload", "0",
		"-mpegts_flags", "+resend_headers",
		"-flush_packets", "1",
		"-f", "mpegts",
		udp_url,
	])

	var res: Dictionary = OS.execute_with_pipe(ffmpeg, args, false)
	if res.is_empty() or not res.has("stdio") or res["stdio"] == null:
		push_error("CHARM-STREAM échec lancement ffmpeg (%s)" % ffmpeg)
		return false

	_pipe_stdio = res["stdio"]
	_pipe_stderr = res.get("stderr", null)
	_pid = int(res.get("pid", -1))
	_frames_pushed = 0
	_active = true
	print("CHARM-STREAM NVENC started -> %s (%dx%d @ %d FPS, pid=%d)" % [udp_url, _stream_w, _stream_h, _stream_fps, _pid])
	return true


func push_image(img: Image) -> void:
	if not _active or _pipe_stdio == null or img == null:
		return
	if img.get_width() != _stream_w or img.get_height() != _stream_h:
		img.resize(_stream_w, _stream_h, Image.INTERPOLATE_BILINEAR)
	if img.get_format() != Image.FORMAT_RGB8:
		img.convert(Image.FORMAT_RGB8)

	var data: PackedByteArray = img.get_data()
	if data.size() != _stream_w * _stream_h * 3:
		return

	_pipe_stdio.store_buffer(data)
	_frames_pushed += 1

	# Vide périodiquement stderr pour ne jamais saturer le tampon pipe Windows.
	if _pipe_stderr != null and (_frames_pushed % 30) == 0:
		var err_txt := _pipe_stderr.get_as_text()
		if not err_txt.is_empty():
			push_warning("CHARM-FFMPEG: %s" % err_txt.strip_edges())


func stop() -> void:
	if _pipe_stdio != null:
		_pipe_stdio.close()
		_pipe_stdio = null
	if _pipe_stderr != null:
		_pipe_stderr.close()
		_pipe_stderr = null
	if _pid > 0 and OS.is_process_running(_pid):
		OS.kill(_pid)
	_pid = -1
	_active = false
