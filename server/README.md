# ClipIt Groups

## Update an existing Windows host

In the current server folder, run `docker compose stop`. Back up the data folder privately. Extract the new server files into the same folder, replacing the old program files. Keep data beside compose.yaml. The data folder contains the clips, groups and creator public key. Run Start.cmd again and enter the same LAN IPv4 address. Existing groups and invites work at that address. Docker installs FFmpeg during the build to generate thumbnails for existing and new clips. The first view of a group may take a moment while the server creates the JPEGs.

## Start a new server

Start Docker Desktop on the host. Extract the server archive into a permanent folder and run Start.cmd. Select the host's private Ethernet or Wi-Fi IPv4 address. An empty answer permits testing only on the host. Keep the server data directory private. Use docker compose stop from this folder to stop the server.

From a second PC, open http://HOST-IP:5050/health in a browser. Expect ClipIt Groups. If it fails, check the address and Windows Firewall for TCP 5050 on the private network. Keep this port off the public internet.

## Authorize one creator

The NAS uses data/creator.pub, a single P-256 public key in DER SubjectPublicKeyInfo format. The personalized server ZIP includes this file. Keep it inside data alongside the existing group files. Do not copy a private key to the server or include it in a release. The legacy host.key no longer grants creation or owner verification. If creator.pub is missing, creation and owner verification are disabled. Restart the server after replacing the public key.

Only the enrolled Windows account on the authorized PC sees Create Group. The server requires a signed, single-use challenge for creation and legacy owner verification. Other PCs can join and upload normally. To enroll a replacement PC, generate a new non-exportable P-256 key in the Microsoft Platform Crypto Provider named ClipIt.GroupCreator.v1 for that user, export the public key only, replace data/creator.pub and restart the server.

## Group management

Right-click a group in the Groups list to rename it or delete it. Only the owner may do this. Deleting a group permanently removes the group and its shared files for all members. Each member sees the change when they reopen Groups. Older groups may require one-time owner verification from Members from the enrolled PC. Older uploads without a recorded uploader retain their original attribution.

## Use ClipIt

Extract the Windows client and run Start-Test.cmd for the existing test profile. Existing memberships appear under Groups in the left navigation. If using the normal app profile, start ClipIt.exe after quitting the installed copy. Each profile has its own groups.json. To transfer test memberships to a regular profile, close both apps and copy %LOCALAPPDATA%\ClipIt-GroupTest\groups.json to %LOCALAPPDATA%\ClipIt\groups.json only if the destination file does not already exist. Keep these files private.

Choose Groups > Create Group. On the enrolled PC, enter a display name and group name. Creation uses the public HTTPS address automatically. Copy the displayed Group Code. The creator can retrieve it from Members > Copy Group Code, including for groups created before this update. Use Identity to set a name, icon and color for that group. Changes to your identity also update earlier uploads linked to your membership. Members choose Groups > Join Group, enter the Group Code and choose a name, icon and color in Identity before joining. Short codes connect to https://clips.bkummer.com by default. For local testing only, set CLIPIT_GROUP_SERVER to the NAS LAN address before launching ClipIt.

Open a clip in Your Clips and choose Upload to Group, or right-click a clip and choose Share to group. Select the group, enter a clip name and select Upload. Members can open that group, select Refresh and click the clip. The Windows client streams video from the server using HTTP byte ranges. It does not save a playback copy in the local library or create a temporary MP4. Volume changes apply only to this viewer. Members shows the current roster. Leave removes the current membership and keeps shared clips in the group. Save an invite before leaving if you want to rejoin.

Use HTTP only on a trusted LAN. Anyone with the Group Code can join in ClipIt and upload clips. Names must be unique within a group. ClipIt ignores capitalization and surrounding spaces when checking names. On the website, use Link ClipIt with the name set up in the group and its Group Code. Only existing ClipIt group members can sign in. Anyone with the Group Code and a member’s name can post or change likes under that name. Members with duplicate names in older groups must choose unique names in ClipIt before signing in. Browser sessions survive server restarts and have no server-side expiration. Browsers limit cookie lifetime, so the site renews the cookie each time you load the group. Signing out revokes that browser's session. Leaving a group in ClipIt revokes all browser sessions linked to that membership. The server accepts up to 512 MiB per clip and 50 GiB total.

## Publish the viewer

1. Update the NAS server first. Keep the existing LAN address so existing memberships work. Verify that http://HOST-IP:5050/ displays the ClipIt login page. The browser requires HTTPS to keep a session outside localhost.
2. In the DNS zone for bkummer.com, add a CNAME named clips pointing to photos.bkummer.com. Verify the HTTPS certificate covers clips.bkummer.com. Configure HFS to redirect HTTP to HTTPS for this hostname.
3. In HFS Admin > Plugins > reverse-proxy add a route for hostname clips.bkummer.com, path /, destination http://HOST-IP:5050 and Rewrite false. Replace HOST-IP with the actual address entered in Start.cmd. Use 127.0.0.1 only for a loopback binding. Keep the NAS data folder private and do not forward port 5050 on the router.
4. Open https://clips.bkummer.com from a phone on cellular data. Enter a name and Group Code. Verify the group, thumbnails, playback and seeking. Sign out and verify an unknown name cannot sign in. Confirm a repeat visit opens the group and that signing out requires signing in again. The name is a display label and the code grants access.
