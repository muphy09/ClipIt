# ClipIt Groups LAN test

Start Docker Desktop on the host. Extract the server archive, run Start.cmd and select the host's private IPv4 address. Use the Ethernet or Wi-Fi address for the network shared by both PCs. An empty answer permits testing only on the host. Keep data/host.key private and keep the data folder beside compose.yaml. Use docker compose stop from this folder to stop the server. Run Start.cmd to restart it.

From the second PC, open http://HOST-IP:5050/health in a browser. Expect ClipIt Groups. If it fails, check the IP address and Windows Firewall for TCP 5050 on the private network. Do not forward this port on the router.

Extract the Windows client on both PCs and run Start-Test.cmd. Open Your Clips > Groups. Enter a display name, the server address printed by Start.cmd, the private host key and a group name. Create the group and copy the invite. The second PC needs only a display name and invite code. Use Import clips to add a test MP4, then right-click it and choose Share to group. Refresh on the other PC and select Play selected.

Use a trusted LAN for this test. HTTP sends credentials and clips in clear text. Members can share their invite and choose their own display names. The test has no member removal, unsharing or invite rotation. Playback downloads a temporary copy. The server accepts up to 512 MiB per clip and 50 GiB total. Keep the test server off the public internet.
