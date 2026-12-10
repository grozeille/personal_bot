class_name AvatarControlServer
extends RefCounted
## Serveur TCP JSON délimité par '\n' sur le port 9060 (multi-clients : TabletApp + LocalVoiceServer).

signal message_received(msg: Dictionary, peer_ip: String, peer: StreamPeerTCP)

const DEFAULT_PORT := 9060
const MAX_LINE_BYTES := 16384

class PeerState:
	var peer: StreamPeerTCP
	var ip: String
	var buffer: String = ""

	func _init(p: StreamPeerTCP) -> void:
		peer = p
		ip = p.get_connected_host()

var _server := TCPServer.new()
var _peers: Array[PeerState] = []
var _port := DEFAULT_PORT
var _running := false
var _messages_received: int = 0

var is_running: bool:
	get: return _running

var client_count: int:
	get: return _peers.size()

var messages_received: int:
	get: return _messages_received


func start(port: int = DEFAULT_PORT) -> bool:
	stop()
	_port = port
	var err := _server.listen(_port, "0.0.0.0")
	if err != OK:
		push_error("CHARM-TCP impossible d'écouter sur :%d (err=%d)" % [_port, err])
		return false
	_running = true
	print("CHARM-TCP listening on 0.0.0.0:%d" % _port)
	return true


func stop() -> void:
	for state in _peers:
		state.peer.disconnect_from_host()
	_peers.clear()
	if _running:
		_server.stop()
	_running = false


func poll() -> void:
	if not _running:
		return

	while _server.is_connection_available():
		var peer := _server.take_connection()
		if peer != null:
			peer.set_no_delay(true)
			var st := PeerState.new(peer)
			_peers.append(st)
			print("CHARM-TCP client connected: %s (total=%d)" % [st.ip, _peers.size()])

	var idx := _peers.size() - 1
	while idx >= 0:
		var state := _peers[idx]
		state.peer.poll()
		var status := state.peer.get_status()
		if status == StreamPeerTCP.STATUS_ERROR or status == StreamPeerTCP.STATUS_NONE:
			print("CHARM-TCP client disconnected: %s" % state.ip)
			_peers.remove_at(idx)
			idx -= 1
			continue

		if status == StreamPeerTCP.STATUS_CONNECTED:
			var avail := state.peer.get_available_bytes()
			if avail > 0:
				var chunk := state.peer.get_utf8_string(avail)
				if not chunk.is_empty():
					state.buffer += chunk
					if state.buffer.length() > MAX_LINE_BYTES:
						state.buffer = state.buffer.right(MAX_LINE_BYTES)
					_drain_lines(state)
		idx -= 1


func _drain_lines(state: PeerState) -> void:
	while true:
		var nl := state.buffer.find("\n")
		if nl < 0:
			break
		var line := state.buffer.substr(0, nl).strip_edges()
		state.buffer = state.buffer.substr(nl + 1)
		if line.is_empty():
			continue
		var parsed = JSON.parse_string(line)
		if typeof(parsed) == TYPE_DICTIONARY:
			_messages_received += 1
			message_received.emit(parsed, state.ip, state.peer)
		else:
			send_json(state.peer, {"type": "ack", "ok": false, "error": "invalid_json"})


func send_json(peer: StreamPeerTCP, payload: Dictionary) -> void:
	if peer == null or peer.get_status() != StreamPeerTCP.STATUS_CONNECTED:
		return
	var line := JSON.stringify(payload) + "\n"
	peer.put_data(line.to_utf8_buffer())
