# Visages — SVG

Les fichiers `.svg` de ce dossier et de `parts/` sont la **seule source de vérité visuelle** (pas de description détaillée du dessin dupliquée ici pour éviter la désynchronisation).

## Grille commune (ne pas changer d'un fichier à l'autre)

- `viewBox="0 0 800 550"` — ratio 1,45
- Cadre : `rect x=10 y=10 w=780 h=530 rx=30`, contour blanc 5 px, fond noir
- Couleur cyan : `#8EDCE9` (142, 220, 233)
- Groupes `id="eyes"` / `id="mouth"` (variantes suffixées autorisées : `eyes-*`, `mouth-*`)

## Fichiers de référence auteur

`01-happy.svg` à `16-kawaii.svg` (référence d'auteur, non lus directement à l'exécution ; ouvrir les SVG pour le rendu exact).

## Bibliothèque de parties (`parts/`, source du rendu)

Un fichier SVG par élément (`eye-*`, `cheek-*`, `mouth-*`, `hat-*`, `beard-*`), tous dans le même repère `viewBox="0 0 800 550"` (coordonnées directement composables). Les visages sont assemblés par composition des parties partagées dans `src/MuseTablet/EveFace/SvgFaceLoader.cs`.

## Utilisation dans MuseTablet

`src/MuseTablet/EveFace/SvgFaceLoader.cs` embarque `docs/faces/parts/*.svg`
en ressources (le préfixe historique `TabletApp.Faces.Parts.` subsiste dans
le `.csproj`, simple nom de ressource), les met en cache (`SKPicture`
partagés) et compose chaque émotion via sa table de composition ;
`FacePainter` dessine les calques à FPS adaptatif (30/15/5, glow désactivé).
L'ancien self-test (`--self-test`, `FaceEquivalence`) appartenait à
`TabletApp` et n'a pas été porté ; la couverture équivalente est dans
`tests/MuseTablet.Tests/MuseFaceFramingTests.cs`.

## Glow

Volontairement absent des SVG : style plat façon EVE (le glow éventuel est un effet SkiaSharp `SKMaskFilter.CreateBlur`).
