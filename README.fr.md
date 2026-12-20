<p align="center"><img src="logo.png" alt="GuestAccess" width="480"></p>

<h1 align="center">GuestAccess pour Jellyfin</h1>

<p align="center">
Partagez un titre avec n'importe qui grâce à un lien qui expire.<br>
Aucun compte à créer, rien d'autre de visible sur votre serveur, tout est nettoyé automatiquement.
</p>

<p align="center">
<img alt="Jellyfin 10.10 à 12.4+" src="https://img.shields.io/badge/Jellyfin-10.10%20%C3%A0%2012.4%2B-00a4dc">
</p>

<p align="center"><a href="README.md">Read in English</a></p>

---

## Fonctionnalités

- **Partagez presque tout** : un film, une série, une saison, un épisode, de la musique, un livre audio, des photos, un livre, une collection, une playlist, un dossier ou une chaîne TV.
- **Aucun compte pour l'invité** : il ouvre le lien et arrive sur le titre, déjà connecté.
- **Usage unique ou partagé** : un lien peut servir à une seule personne, ou à toutes celles à qui vous l'envoyez, avec une limite facultative de spectateurs simultanés.
- **Regarder ensemble** : les invités peuvent rejoindre un groupe SyncPlay avec vous et suivre votre lecture.
- **En un clic depuis un titre** : un bouton de partage se trouve à côté de lecture et favori sur la page de chaque film, série, saison, épisode ou collection.
- **Tout dans le tableau de bord** : créer, copier, prolonger et révoquer des liens, voir qui regarde, et régler chaque option depuis le tableau de bord de Jellyfin.
- **Confinement côté serveur** : un invité n'accède qu'à ce que vous avez partagé, quelle que soit l'application utilisée.
- **Nettoyage automatique** : à l'expiration ou à la révocation d'un lien, le compte temporaire, ses appareils et ses accès sont supprimés.
- **Rien à configurer hors de Jellyfin** : installation depuis le catalogue ; aucun fichier à modifier, aucune commande.
- **Français et anglais**, selon la langue de Jellyfin.

## Captures d'écran

| Tableau de bord | Nouveau lien |
|---|---|
| ![Tableau de bord](docs/dashboard.png) | ![Nouveau lien](docs/new-link.png) |

| Depuis le menu d'un titre | Ce que voit l'invité |
|---|---|
| ![Fenêtre lien invité](docs/guest-link-dialog.png) | ![Vue invité](docs/guest-view.png) |

## Installation

1. Dans Jellyfin, ouvrez **Tableau de bord → Extensions → Dépôts** et ajoutez un dépôt avec cette adresse :

   ```
   https://raw.githubusercontent.com/autopilot9926/GuestAccess/main/manifest.json
   ```

2. Ouvrez le **Catalogue**, sélectionnez **GuestAccess** et cliquez sur **Installer**.
3. Redémarrez Jellyfin quand il le demande (**Tableau de bord → Redémarrer**).
4. Rechargez une fois le client web. **GuestAccess** apparaît dans le menu du tableau de bord, et **Lien invité** dans le menu **⋯** de chaque titre.

Fonctionne avec **Jellyfin 10.10, 10.11 et 12.x** (testé avec 10.10.7, 10.11.0, 10.11.11, 12.0 et 12.4) : le catalogue propose de lui-même la version adaptée à votre serveur. Fonctionne avec l'image Docker officielle, l'image linuxserver.io et les installations classiques, y compris derrière un reverse proxy ou avec une URL de base.

## Utilisation

### Créer un lien

- **Depuis un titre** : cliquez sur le bouton de partage de sa page, ou ouvrez le menu **⋯** d'un film, d'une série, d'un album… et choisissez **Lien invité**. Choisissez la durée de validité, si plusieurs personnes peuvent l'utiliser, et éventuellement **Regarder ensemble**.
- **Depuis le tableau de bord** : **Tableau de bord → GuestAccess → +**, cherchez un titre, choisissez la durée et les options, ajoutez une note facultative (pour vous souvenir à qui il est destiné) et cliquez sur **Créer le lien**.

Le lien est copié dans le presse-papiers. Envoyez-le comme vous voulez.

### Ce que reçoit l'invité

L'invité ouvre le lien et arrive directement sur le titre, connecté à un compte temporaire. La navigation, l'accueil et la recherche sont masqués, et le serveur ne laisse ce compte accéder qu'à ce que vous avez partagé : une saison sans le reste de la série, un film avec ses autres versions et ses bandes-annonces, une collection avec son contenu. Si le navigateur est déjà connecté à un vrai compte Jellyfin, l'invité est prévenu avant d'être basculé.

### Gérer les liens

**Tableau de bord → GuestAccess** liste les liens actifs, combien de fois ils ont été ouverts et qui regarde. Chaque lien peut être **recopié**, **prolongé** d'un jour ou **révoqué**. Les liens terminés vont dans l'**Historique**.

## Réglages

Tous les réglages sont dans **Tableau de bord → GuestAccess**, dans des sections repliables.

| Réglage | Par défaut | Description |
|---|---|---|
| Autoriser la création de liens | Oui | Désactivé, aucun nouveau lien ; les liens déjà envoyés fonctionnent jusqu'à leur expiration. |
| Usage unique par défaut | Oui | Valeur initiale de « plusieurs personnes » à la création. |
| Autoriser les visionnages synchronisés | Oui | Propose l'option SyncPlay dans la fenêtre **Lien invité**. |
| Spectateurs simultanés par lien partagé | 10 | 0 = illimité. Modifiable lien par lien. |
| Durée de validité maximale | 720 h | S'applique aussi aux prolongations. |
| Adresse publique du serveur | vide | À renseigner derrière un reverse proxy (ex. `https://jellyfin.example.com`). |
| Transcodage / remuxage / débit | Oui / Oui / serveur | Droits de lecture accordés aux invités. |
| Interface simplifiée pour les invités | Oui | Masque l'accueil, le menu et la recherche (visuel ; l'accès est contrôlé par le serveur). |
| Qui peut partager | Administrateurs | Éventuellement tous les utilisateurs ou certains, avec un nombre maximal de liens actifs. Un utilisateur ne peut partager que ce qu'il peut regarder. |
| Exiger une connexion pour lire les médias | Oui | Voir [Sécurité](#sécurité). |
| Contrôler les droits de lecture de tous les utilisateurs | Oui | Voir [Sécurité](#sécurité). |
| Interdire aux invités les autres plugins | Oui | Des plugins peuvent être autorisés un par un (un plugin de saut d'intro, par exemple). |
| Pouvoir recopier un lien actif | Oui | Désactivé, un lien n'est affiché qu'une fois, à sa création. |
| Tentatives invalides avant ralentissement | 20 | Par adresse, sur 10 minutes. |

**Révoquer tous les liens** (section Sécurité) met fin à tous les liens et supprime tous les comptes invités en une fois. La désinstallation du plugin le fait automatiquement.

## Sécurité

- **Confinement côté serveur.** Chaque lien reçoit un tag aléatoire posé sur les éléments partagés ; le compte temporaire de l'invité n'accède qu'aux éléments portant ce tag. Les autres bibliothèques, titres et résultats de recherche ne lui parviennent jamais, quel que soit le client utilisé.
- **Les invités restent à leur place.** Ils n'accèdent ni aux autres plugins, ni aux autres utilisateurs, sessions, groupes SyncPlay ou chaînes TV, ne peuvent pas créer de playlists ni autoriser d'autres appareils, et ne voient ni les chemins ni la configuration du serveur.
- **Les flux de lecture sont protégés.** Jellyfin sert les flux audio, vidéo et sous-titres sans vérifier qui les demande. GuestAccess exige un utilisateur connecté sur ces routes et vérifie qu'il a le droit d'ouvrir l'élément. Certaines applications (Android TV, lecteurs externes) ouvrent le flux sans renvoyer leur jeton : il est accepté seulement depuis la même adresse réseau, pour un titre que le serveur vient de proposer à un utilisateur connecté qui y a toujours droit. Si un lecteur DLNA qui ne se connecte jamais cesse de fonctionner, décochez **Exiger une connexion pour lire les médias**.
- **Liens impossibles à deviner et jamais journalisés.** Chaque lien contient un jeton aléatoire de 256 bits, conservé par le serveur uniquement sous forme d'empreinte. Le jeton est placé après `#` dans l'adresse : les navigateurs ne l'envoient jamais au serveur ni à un reverse proxy. Les tentatives invalides répétées sont ralenties.
- **Expiration immédiate.** Un lien expiré ou révoqué cesse de fonctionner dès la requête suivante de l'invité, et le compte temporaire est supprimé aussitôt.
- **Aucune modification de votre installation.** Le plugin n'écrit jamais dans les fichiers de Jellyfin ; il ne conserve que ses propres données dans le dossier de données de Jellyfin.

Bon à savoir :

- Derrière un reverse proxy, déclarez-le dans **Tableau de bord → Réseau → Proxys connus** pour que les vraies adresses des visiteurs soient utilisées.
- Les illustrations (affiches, fonds) sont publiques dans Jellyfin par conception et ne sont pas concernées.
- Toutes les personnes qui utilisent un même lien partagé utilisent le même compte temporaire, et partagent donc la progression de lecture.

## Remerciements

GuestAccess est basé sur [ShareLinks](https://github.com/Franciskid/jellyfin-plugin-sharelinks) de Franciskid et reprend des idées de [GuestPass](https://github.com/SurfHost/jellyfin-plugin-guestpass) de SurfHost. Merci à ces deux projets.

## Licence

[GPL-3.0](LICENSE)
