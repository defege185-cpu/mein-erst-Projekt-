## Dashboard PC — application Windows (sans PowerShell)

**Installation** : téléchargez `DashboardPC-Setup-__VERSION__.exe` ci-dessous, double-cliquez, suivez l'assistant.
L'application apparaît dans le menu Démarrer (et sur le Bureau si vous le choisissez) ; désinstallation par
Paramètres > Applications.

**Sans installation** : `DashboardPC-__VERSION__-portable.exe`, un seul fichier à lancer directement.

Si Windows affiche « Windows a protégé votre ordinateur » : **Informations complémentaires → Exécuter quand même**
(normal pour un programme qui n'est pas signé). Windows demande ensuite l'autorisation administrateur : répondez **Oui**.

**Vérifier que le fichier est authentique** : le fichier `SHA256SUMS.txt` ci-dessous contient l'empreinte de chaque fichier.
Dans PowerShell, tapez `Get-FileHash .\NOM-DU-FICHIER` puis comparez le résultat avec la ligne correspondante
(majuscules et minuscules ne comptent pas). Si l'empreinte est différente, ne lancez pas le fichier et supprimez-le.

**🎬 Vidéo de démonstration** (4K, anglais, sous-titres) : `DashboardPC-demo-4K.mp4` ci-dessous (sous-titres aussi dans `DashboardPC-demo-4K.en.srt`).

### Contenu
- Tableau de bord graphique en direct : score de santé, jauges, courbes d'activité et du réseau, disques, historique.
- Analyse automatique d'une vingtaine de points de Windows (lecture seule) et réparations avec confirmation
  (DISM, SFC, chkdsk, netsh, w32tm, pnputil, Microsoft Defender...).
- Mises à jour des logiciels (winget) et de Windows (Windows Update, pilotes compris).
- Rien n'est modifié sans votre accord ; point de restauration avant les réparations ; journal et rapport.

Aucun prérequis : .NET est inclus dans le programme. Windows 10 (1809+) et Windows 11, 64 bits.
Application indépendante, non affiliée à Microsoft. Licence MIT, fournie sans garantie.
