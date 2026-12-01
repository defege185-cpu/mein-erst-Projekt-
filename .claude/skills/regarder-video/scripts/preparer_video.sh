#!/usr/bin/env bash
# Usage : preparer_video.sh <URL> [dossier_de_travail]
# Télécharge la vidéo avec yt-dlp, puis l'extrait en images avec FFmpeg :
#   1 image/seconde, ou 1 image/5 secondes si la vidéo dure plus de 3 minutes.
set -euo pipefail

URL="${1:?Usage: preparer_video.sh <URL> [dossier]}"
WORK="${2:-$(mktemp -d "${TMPDIR:-/tmp}/regarder-video.XXXXXX")}"
mkdir -p "$WORK/images"

for outil in yt-dlp ffmpeg ffprobe; do
  command -v "$outil" >/dev/null || { echo "ERREUR: $outil introuvable" >&2; exit 2; }
done

# 1) Téléchargement (qualité modérée suffit pour regarder ; titre/description gardés à part)
yt-dlp --no-playlist --no-progress \
  -f "bv*[height<=720]+ba/b[height<=720]/bv*+ba/b" \
  --merge-output-format mp4 \
  --write-info-json \
  -o "$WORK/video.%(ext)s" "$URL" >&2

VIDEO="$(ls "$WORK"/video.* | grep -v '\.info\.json$' | head -1)"

# 2) Durée
DUREE="$(ffprobe -v error -show_entries format=duration -of default=nw=1:nk=1 "$VIDEO")"
DUREE_INT="${DUREE%.*}"

if [ "${DUREE_INT:-0}" -gt 180 ]; then INTERVALLE=5; else INTERVALLE=1; fi

# 3) Découpage en images (largeur 768 px pour rester lisible et léger)
ffmpeg -v error -i "$VIDEO" -vf "fps=1/${INTERVALLE},scale=768:-2" -q:v 4 \
  "$WORK/images/img_%05d.jpg"

NB="$(ls "$WORK/images" | wc -l | tr -d ' ')"

TITRE="$(python3 -c 'import json,sys;print(json.load(open(sys.argv[1])).get("title",""))' "$WORK/video.info.json" 2>/dev/null || true)"

echo "DOSSIER=$WORK"
echo "VIDEO=$VIDEO"
echo "TITRE=$TITRE"
echo "DUREE_SECONDES=$DUREE"
echo "INTERVALLE_SECONDES=$INTERVALLE"
echo "NB_IMAGES=$NB"
echo "IMAGES=$WORK/images/img_00001.jpg … img_$(printf '%05d' "$NB").jpg"
echo "(l'image n°N montre l'instant ≈ (N-1)×${INTERVALLE} s)"
