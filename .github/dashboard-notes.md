## Dashboard PC pour Windows 11 (et 10)

Téléchargez `DashboardPC-__VERSION__.zip` ci-dessous, faites un clic droit → **Extraire tout**,
puis double-cliquez sur **`Lancer-Dashboard.bat`** et répondez **Oui** à la demande administrateur.
Si Windows affiche « Windows a protégé votre ordinateur » : **Informations complémentaires → Exécuter quand même**.

**Vérifier que le fichier est authentique** : le fichier `SHA256SUMS.txt` ci-dessous contient l'empreinte de chaque fichier.
Dans PowerShell, tapez `Get-FileHash .\NOM-DU-FICHIER` puis comparez le résultat avec la ligne correspondante
(majuscules et minuscules ne comptent pas). Si l'empreinte est différente, ne lancez pas le fichier et supprimez-le.

### Contenu
- Tableau de bord graphique en direct : score de santé, jauges processeur / mémoire / carte graphique / disque,
  courbes d'activité et du réseau, disques, historique du score.
- Analyse automatique d'une vingtaine de points de Windows (lecture seule) et réparations proposées avec
  les outils officiels (DISM, SFC, chkdsk, netsh, w32tm, pnputil, Microsoft Defender...).
- Mises à jour des logiciels (winget) et de Windows (Windows Update, pilotes compris).
- Rien n'est modifié sans confirmation ; point de restauration avant les réparations ; journal et rapport.

Application indépendante, non affiliée à Microsoft. Licence MIT, fournie sans garantie.
