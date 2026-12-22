# Dashboard PC — application Windows (sans PowerShell)

<img src="docs/icone.png" width="64" align="right" alt="">

Vraie application Windows : un programme **`DashboardPC.exe`** avec son icône, son **installateur**
(menu Démarrer, Bureau, désinstallation dans Paramètres > Applications) et une version **portable** en un seul fichier.
Elle n'utilise **pas PowerShell** : elle est écrite en C# (.NET 8, WPF) et appelle directement les API et outils officiels de Windows.

**Français, English, Deutsch** : langue de Windows par défaut, boutons FR · EN · DE en haut de la fenêtre (l'application redémarre dans la langue choisie).

## 🎬 Vidéo de démonstration (anglais, sous-titres, 4K)

[![Dashboard PC – demo](docs/video/preview.gif)](docs/video/DashboardPC-demo-4K.mp4)

**[▶ Regarder / télécharger la vidéo 4K (MP4, 77 s)](https://github.com/defege185-cpu/mein-erst-Projekt-/releases/download/dashboard-app-v2.4.0/DashboardPC-demo-4K.mp4)**
· sous-titres anglais incrustés et aussi en piste séparée ([fichier .srt](docs/video/DashboardPC-demo-4K.en.srt)).

Mêmes fonctions que la [version PowerShell](../dashboard-windows/README.md) :

- **Tableau de bord graphique en direct** : score de santé sur 100, jauges processeur / mémoire / carte graphique / disque,
  courbes d'activité et du réseau, disques, résultats par catégorie, évolution du score, fiche du PC, températures.
- **Jauges du processeur, de la mémoire, de la carte graphique, du disque et de la carte mère** : modèle, utilisation,
  température quand Windows la fournit, couleurs bleu froid / jaune tiède / rouge chaud, et un lien « Voir tous les détails »
  (fréquences, cache, barrettes de mémoire, pilote, SMART du disque, BIOS, Secure Boot, TPM…).
- **Courbes modernes** (activité et réseau) : courbes lissées avec dégradé, valeurs au survol, et boutons pour afficher
  une seule courbe (Processeur, Mémoire, Carte graphique, Réception, Envoi) avec sa moyenne, son minimum et son maximum.
- **Évolution du score de santé** : courbe avec zones bon / moyen / faible, chiffres clés (score, évolution, moyenne,
  meilleur / pire) ; un clic sur un point affiche le détail de cette analyse (problèmes trouvés).
- **Marques détectées** sous chaque jauge (badges aux couleurs de la marque : intel, AMD Ryzen, NVIDIA GeForce RTX, ASUS / ROG,
  MSI, ZOTAC, GIGABYTE, Samsung, Kingston FURY, Corsair, G.Skill, WD…). Logos personnels possibles : déposez `nom-de-la-marque.png`
  dans le dossier des logos. **Température en degrés dans chaque cercle**, sous le pourcentage.
- **Nouveaux boutons (2.5)** : icônes Windows 11 sur les boutons et les onglets, survol lumineux, effet d'appui, contour visible
  au clavier, trait de couleur sous l'onglet choisi, boutons de réparation en dégradé orange-rouge.
- **Raccourcis clavier** : F5 analyser, Ctrl+1 à Ctrl+6 onglets, Ctrl+U mises à jour, Ctrl+F rechercher une commande,
  Ctrl+E rapport, Ctrl+, apparence, Échap fermer, F1 aide (liste complète dans l'onglet À propos).
- **⚙ Apparence** : 10 thèmes (dont Clair et Sable), 12 couleurs d'accent, transparence « verre » de Windows 11 (Mica, Mica Alt,
  Acrylique) avec 7 niveaux d'opacité ; barres pleines, en dégradé ou en segments (6 épaisseurs) ; anneaux pleins ou en pointillés ;
  courbes lissées, droites ou en escalier, 5 épaisseurs, dégradé léger ou fort, halo, points ; santé du PC en barre ou en cercle.
- **Analyse automatique** (au démarrage puis toutes les heures, en lecture seule) de 22 points de Windows et
  **réparations avec confirmation** : la fenêtre affiche les actions exactes et attend « Oui » (« Non » par défaut),
  point de restauration créé avant, boîte à outils de 12 réparations.
- **Mises à jour** des logiciels (winget) et de Windows (Windows Update, pilotes compris), toujours confirmées.
- **Terminal** en trois parties : **CMD** (35 commandes : réparation, réseau, disques, informations, énergie, système — dont `tree`,
  `tasklist`, `netstat`, `tracert`, `shutdown /r /o`…), **PowerShell** (23 commandes prêtes à l'emploi : fiche du PC, programmes
  gourmands, erreurs des dernières 24 h, Defender, santé SMART des disques, plus gros fichiers, programmes connectés à Internet,
  logiciels installés…) et **Exécuter (Win+R)** (23 raccourcis : `services.msc`, `devmgmt.msc`, `diskmgmt.msc`, `eventvwr.msc`,
  `regedit`, `msconfig`, `appwiz.cpl`, `ncpa.cpl`, `%temp%`…). Explication, durée et avertissement pour chacune ; résultat dans une
  console intégrée ; ouverture possible dans une vraie fenêtre CMD ou PowerShell administrateur. L'application elle-même n'utilise
  pas PowerShell : seules les commandes PowerShell que vous lancez l'utilisent.
- **Journal** et **rapport** en page web.

## Installer
Sur la page des publications du dépôt, publication « Dashboard PC … (application Windows) » :
- **`DashboardPC-Setup-<version>.exe`** : installateur (recommandé) ;
- **`DashboardPC-<version>-portable.exe`** : sans installation, à lancer directement.

Windows demande l'autorisation administrateur à chaque lancement (nécessaire pour analyser et réparer).
Si Windows affiche « Windows a protégé votre ordinateur » : **Informations complémentaires → Exécuter quand même**
(le programme n'est pas signé numériquement). Aucun prérequis : .NET est inclus. Windows 10 (1809+) et 11, 64 bits.

## Sans PowerShell : ce qui est utilisé à la place
| Besoin | Moyen utilisé |
|---|---|
| Intégrité de Windows | API officielle DISM (`dismapi.dll`), puis `dism.exe` / `sfc.exe` pour réparer |
| Matériel, disques, antivirus, pilotes, points de restauration | WMI (`System.Management`) : `MSFT_PhysicalDisk`, `MSFT_Volume`, `MSFT_MpComputerStatus`, `Win32_PnPEntity`, `SystemRestore`… |
| Services | `ServiceController` et `sc.exe` |
| Journaux d'événements (écrans bleus, plantages) | `EventLogReader` |
| Pare-feu | registre en lecture, `netsh advfirewall` pour réactiver |
| Defender | `MpCmdRun.exe` (définitions, analyse rapide), WMI `MSFT_MpPreference` |
| Corbeille, mémoire, processeur | API Windows (`shell32`, `kernel32`) |
| Windows Update | API COM officielle `Microsoft.Update.Session` |
| Logiciels | `winget.exe` |
| Réseau, heure | .NET (`NetworkInformation`, `HttpClient`), `ipconfig`, `netsh`, `w32tm` |

## Compiler soi-même
```
dotnet publish DashboardPC/DashboardPC.csproj -c Release -o publish
```
(.NET 8 SDK sous Windows.) Le résultat est `publish\DashboardPC.exe`, autonome. L'installateur se compile avec
Inno Setup 6 : `iscc installer\DashboardPC.iss` après avoir copié l'exe dans `dist\`.

## Tests
À chaque modification, GitHub Actions compile l'application sur Windows, lance `DashboardPC.exe --selftest`
(catalogue, score, lecture de winget, **analyse complète**, réparation sans risque « vider le cache DNS », mesures en direct),
puis `DashboardPC.exe --capture` (vraie fenêtre, une capture d'écran par onglet après l'analyse), et crée l'installateur.
Les fichiers produits sont téléchargeables dans l'onglet Actions du dépôt.

Licence MIT, fournie sans garantie. Application indépendante, non affiliée à Microsoft.
