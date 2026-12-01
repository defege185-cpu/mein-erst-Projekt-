# Dashboard PC — Windows 11 (et Windows 10)

Tableau de bord intelligent, gratuit et sans installation : il **surveille le PC en direct avec des graphiques**,
**recherche automatiquement les problèmes de Windows** et **propose de les réparer, toujours avec votre confirmation**.
Il met aussi à jour **vos logiciels** (winget) et **Windows** (Windows Update, pilotes compris).

## Démarrer
1. Télécharger **`DashboardPC-<version>.zip`** sur la page des publications du dépôt
   (publication « Dashboard PC »), puis clic droit → **Extraire tout**.
2. Double-cliquer sur **`Lancer-Dashboard.bat`**.
3. Répondre **Oui** quand Windows demande l'autorisation administrateur (nécessaire pour analyser et réparer).

> Si Windows affiche « Windows a protégé votre ordinateur », cliquer sur **Informations complémentaires → Exécuter quand même**
> (normal pour un programme téléchargé qui n'est pas signé).

Rien d'autre à installer : l'application utilise Windows PowerShell 5.1, déjà présent dans Windows 10 et 11.

## Les onglets
| Onglet | Rôle |
|---|---|
| **Tableau de bord** | **Score de santé** sur 100 (anneau coloré), jauges en direct du processeur, de la mémoire, de la carte graphique et du disque Windows, **courbes d'activité** des 2 dernières minutes, **débit réseau** (réception / envoi), barres d'occupation des disques, **résultats par catégorie**, **évolution du score** (30 dernières analyses), mises à jour en attente, fiche du PC, températures quand Windows y a accès. |
| **Diagnostic et réparation** | Résultat de chaque vérification (Critique / À surveiller / Conseil / OK) avec la réparation recommandée. Boîte à outils de réparation utilisable à tout moment. |
| **Mises à jour** | Logiciels avec **winget** et **Windows Update** (sécurité, cumulatives, pilotes, facultatives) : vous cochez, vous confirmez. Raccourcis vers les mises à jour du Microsoft Store et de Microsoft Defender. |
| **Journal** | Tout ce qui a été analysé et fait, sortie des outils Windows, **rapport en page web** (imprimable en PDF). |
| **À propos** | Ce que fait et ne fait pas l'application, mentions légales. |

## Ce qui est vérifié automatiquement (lecture seule)
| Catégorie | Vérifications | Réparation proposée |
|---|---|---|
| Système | Intégrité de l'image Windows (DISM /CheckHealth), redémarrage en attente ou PC allumé depuis longtemps, 17 services essentiels arrêtés ou désactivés (dont Windows Update et BITS), points de restauration | DISM /RestoreHealth + SFC /scannow, redémarrage, relance des services, création d'un point de restauration |
| Disques | Espace libre, fichiers inutiles récupérables (temporaires, corbeille, cache Windows Update, rapports d'erreurs), santé SMART et usure des disques, erreurs du système de fichiers | Nettoyage, chkdsk au redémarrage / Repair-Volume, ouverture de la sauvegarde si un disque faiblit |
| Sécurité | Pare-feu, antivirus (Defender ou autre) et ses définitions, UAC, fichier hosts (redirections suspectes) | Réactivation du pare-feu, de la protection en temps réel, de l'UAC, mise à jour des définitions, fichier hosts d'origine (avec sauvegarde) |
| Réseau | Accès Internet (test officiel Microsoft), DNS, heure de Windows | Vidage du cache DNS, réinitialisation Winsock / TCP-IP, synchronisation de l'horloge |
| Matériel | Périphériques en erreur (code du Gestionnaire de périphériques), écrans bleus et arrêts brutaux (14 jours), file d'impression bloquée, usure de la batterie | Relance des périphériques (pnputil), file d'impression débloquée, diagnostic mémoire, pilotes via Windows Update |
| Mises à jour | Date de la dernière mise à jour Windows | Recherche/installation, réparation de Windows Update |
| Performances | Logiciels qui plantent souvent, programmes au démarrage, mémoire saturée | Mises à jour, applications au démarrage, Gestionnaire des tâches |

**Boîte à outils** (à tout moment) : réparer les fichiers de Windows (DISM + SFC), nettoyer les fichiers inutiles,
vider le cache DNS, réinitialiser le réseau, synchroniser l'horloge, analyse rapide antivirus, définitions Defender,
débloquer l'impression, réparer Windows Update, redémarrer l'Explorateur, réinitialiser le cache du Store,
créer un point de restauration.

## Automatique, mais rien sans votre accord
- L'analyse se lance **au démarrage puis toutes les heures** (option). Elle est **en lecture seule**.
- Dès qu'un problème est trouvé, l'application **propose** la réparation recommandée (option) : une fenêtre affiche
  **la liste exacte des actions** (commandes, durée, redémarrage éventuel) et attend **Oui** (**Non** par défaut).
  Elle ne repropose pas les mêmes problèmes à chaque analyse.
- Un **point de restauration Windows** est créé avant les réparations (option cochée par défaut).
- Les réparations longues (DISM, SFC, Windows Update...) tournent en arrière-plan : la fenêtre reste fluide et
  affiche l'étape en cours et le temps écoulé. Une seule opération à la fois.
- Les mises à jour sont **recherchées** automatiquement au démarrage (option), jamais installées sans confirmation.
- Tout est noté dans `%LOCALAPPDATA%\DashboardPC\journal.log` ; l'historique du score est dans `historique.json`.

## Ce qu'il ne fait volontairement pas
Pas de « nettoyeur de registre », pas de désactivation de Windows Update, de Defender ou du pare-feu, pas d'astuces
sans effet prouvé, aucun pilote, BIOS ou firmware modifié directement (les pilotes viennent de Windows Update),
aucun contournement d'activation ou de licence, aucune donnée personnelle envoyée, aucune publicité.
Pour optimiser Windows pour les jeux ou retirer les applications inutiles, voir l'[Optimiseur PC](../optimiseur-windows/README.md).

## Limites
- Les températures du processeur ne sont lisibles que si le PC fournit un capteur ACPI à Windows ; celle de la
  carte graphique est lue pour les cartes NVIDIA (`nvidia-smi`, installé avec le pilote officiel).
- La réparation d'un disque défaillant est impossible par logiciel : l'application recommande alors une sauvegarde.
- Certaines réparations (Defender avec la protection contre les falsifications, stratégies d'entreprise) peuvent être
  refusées par Windows : l'application l'indique et ouvre la page de Windows concernée.

## Tests
`tests/Test-Dashboard.ps1` vérifie la syntaxe, l'encodage, le catalogue (chaque réparation citée existe et affiche ses actions),
le score, la lecture de winget, lance **l'analyse complète** (dans la fenêtre et en arrière-plan) et charge l'interface.
Ces tests et des captures d'écran de chaque onglet tournent automatiquement sur Windows Server 2022 et 2025 (GitHub Actions).

Licence MIT, fournie sans garantie. Application indépendante, non affiliée à Microsoft.
