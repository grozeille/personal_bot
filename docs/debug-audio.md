# Debug audio des discussions

> **Legacy (ancienne app locale)** : les outils `--probe-mic` et
> `--record-debug` décrits ci-dessous appartenaient à `TabletApp`
> (archivée sur `old_version`) et **n'ont pas été portés dans MuseTablet**.
> Réaligné le 24 déc. 2026. Pour MuseTablet, le debug audio passe par les
> logs et les options CLI actuelles (voir plus bas) ; cette page est
> conservée comme référence historique et pour les fixtures WAV qu'elle
> a pu produire.

## Quand le robot n'entend pas (MuseTablet)

1. **Logs d'abord** : `%LOCALAPPDATA%\MuseTablet\muse.log` (micro/STT/tâches)
   et `muse-agent-trace.log` (événements `/chat/subscribe`, appels d'outils).
   Récupération depuis le PC (le `P:` n'existe pas en SSH) :
   `scp -i ~/.ssh/id_robot_ed25519 'mathi@192.168.0.52:"%LOCALAPPDATA%/MuseTablet/muse.log"' .`
2. **Wake word** : `--wake-collect` (collecteur 5 essais, mémoire tampon
   `wake-debug/wake_*.wav`, max 10 fichiers), `--test-wake <pcm>` (rejoue un
   échantillon dans le moteur ONNX), `--wake-threshold <float>`,
   `--no-wake-word`. Seuils actuels : `0.52`, patience 2, gain adaptatif,
   vérification STT du préfixe « Hey Patate » (voir ADR-16 du doc de suivi).
3. **Audio système** : `--reset-audio` (réinitialise Intel SST/`Audiosrv`
   sans UAC, utilisée par la tâche planifiée SYSTEM) ; Paramètres → Audio
   pour speaker A2DP / micro interne et bouton *Reset audio*.
4. **STT** : Paramètres → STT (ordre PC Whisper CUDA ↔ Meta ASR, quota) ;
   en session SSH le micro est souvent inaccessible (pas de session audio)
   — les sondes micro se font en local sur la tablette.

## Anciens outils TabletApp (historique, non portés)

- Sonde micro `--probe-mic` : listait les entrées WinMM, défauts par rôle,
  volume/muet, mesurait 6 s de parole (RMS max vs seuil 500).
- Enregistreur `--record-debug` : écrivait par tour `turn-<session>-<n>-mic.wav`
  (16 kHz), `-robot.wav` (24 kHz) et un sidecar JSON dans
  `%LOCALAPPDATA%\TabletApp\debug-audio\`, purgé à 48 h / 200 Mo.
  Ces WAV servaient aussi de fixtures (bruit de pièce) et de données pour
  l'empreinte vocale (issue #47, toujours ouverte).
