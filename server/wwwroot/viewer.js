const byId = id => document.getElementById(id);
const login = byId("login");
const library = byId("library");
const player = byId("player");
const video = player.querySelector("video");
const status = byId("status");
const clips = byId("clips");

function signedOut(message = "") {
  player.close();
  clips.replaceChildren();
  byId("viewer").textContent = "";
  byId("logout").hidden = library.hidden = true;
  login.hidden = false;
  status.textContent = message;
}

function tile(clip) {
  const button = document.createElement("button");
  button.className = "tile";
  const image = document.createElement("img");
  image.alt = "";
  image.loading = "lazy";
  image.src = "/web/clips/" + clip.id + "/thumbnail";
  const title = document.createElement("span");
  title.textContent = clip.title;
  const details = document.createElement("small");
  details.textContent = clip.member + " · " + new Date(clip.shared).toLocaleDateString();
  button.append(image, title);
  if (clip.game) {
    const game = document.createElement("small");
    game.className = "game";
    game.textContent = clip.game;
    button.append(game);
  }
  button.append(details);
  button.onclick = () => {
    byId("title").textContent = clip.title;
    byId("error").textContent = "";
    video.src = "/web/clips/" + clip.id;
    player.showModal();
    video.play().catch(() => {});
  };
  return button;
}

async function refresh() {
  const response = await fetch("/web/clips");
  if (response.status === 401) {
    signedOut(library.hidden ? "" : "Your session ended. Enter your group code again.");
    return;
  }
  if (!response.ok) throw new Error();
  const data = await response.json();
  byId("group").textContent = data.name;
  byId("viewer").textContent = data.viewer;
  clips.replaceChildren(...data.clips.map(tile));
  login.hidden = true;
  library.hidden = byId("logout").hidden = false;
  status.textContent = data.clips.length ? "" : "No clips have been shared yet.";
}

async function run(action) {
  status.textContent = "";
  try { await action(); }
  catch { status.textContent = "Couldn’t reach ClipIt. Please try again."; }
}

login.onsubmit = event => {
  event.preventDefault();
  const button = login.querySelector("button");
  button.disabled = true;
  run(async () => {
    const response = await fetch("/web/session", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ name: byId("name").value.trim(), code: byId("code").value.trim() })
    });
    if (response.status === 401) { status.textContent = "Check your Group Code and try again."; return; }
    if (response.status === 400) { status.textContent = "Enter your name."; return; }
    if (!response.ok) throw new Error();
    byId("code").value = "";
    await refresh();
  }).finally(() => { button.disabled = false; });
};
byId("logout").onclick = () => run(async () => {
  const response = await fetch("/web/session", { method: "DELETE" });
  if (!response.ok) throw new Error();
  signedOut();
});
byId("refresh").onclick = () => run(refresh);
byId("close").onclick = () => player.close();
player.onclose = () => {
  video.pause();
  video.removeAttribute("src");
  video.load();
};
video.onerror = () => { byId("error").textContent = "Unable to play this clip. Refresh the group and try again."; };
run(refresh);
