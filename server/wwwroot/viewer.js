const byId = id => document.getElementById(id);
const login = byId("login");
const library = byId("library");
const player = byId("player");
const video = player.querySelector("video");
const status = byId("status");
const clips = byId("clips");

const comments = byId("comments");
const heart = byId("heart");
const input = byId("comment");
const post = byId("post");
const viewport = window.visualViewport;
const touchScreen = matchMedia("(pointer: coarse)");

// Some phones move the visual viewport over the layout viewport instead of resizing it.
function fitComposer() {
  const typing = player.open && document.activeElement === input && touchScreen.matches;
  player.classList.toggle("typing", typing);
  if (!typing) return;
  const height = viewport?.height ?? window.innerHeight;
  player.style.setProperty("--visible-height", height + "px");
  player.style.setProperty("--visible-top", (viewport?.offsetTop ?? 0) + "px");
  player.classList.toggle("compact", height < 540);
  player.classList.toggle("short", height < 270);
}

input.addEventListener("focus", fitComposer);
input.addEventListener("blur", fitComposer);
viewport?.addEventListener("resize", fitComposer);
viewport?.addEventListener("scroll", fitComposer);
window.addEventListener("resize", fitComposer);
const likeNotice = "This name already liked the clip. Use the original sign-in to remove that like.";
let active = null;
let read = null;
let posting = false;

function element(tag, text, cls) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (cls) node.className = cls;
  return node;
}

function signedOut(message = "") {
  if (player.open) player.close();
  clips.replaceChildren();
  byId("viewer").textContent = "";
  byId("logout").hidden = library.hidden = true;
  login.hidden = false;
  status.textContent = message;
}

function person(clip) {
  const row = element("div", undefined, "person");
  const avatar = element("span", undefined, "avatar");
  if (/^#[0-9a-f]{6}$/i.test(clip.color)) avatar.style.backgroundColor = clip.color;
  if (clip.avatar && /^[A-Za-z]+$/.test(clip.avatar)) {
    const img = element("img");
    img.alt = "";
    img.src = "/profiles/" + clip.avatar + ".png";
    avatar.append(img);
  } else {
    avatar.textContent = clip.member.slice(0, 1).toUpperCase();
  }
  row.append(avatar, element("span", clip.member, "ellipsis"));
  return row;
}

function sharedDate(clip) {
  return new Date(clip.shared).toLocaleDateString(undefined, { month: "short", day: "numeric", year: "numeric" });
}

function tile(clip) {
  const button = element("div", undefined, "tile");
  const open = element("button", undefined, "openClip");
  const header = element("div", undefined, "tileHeader");
  header.append(person(clip), element("time", sharedDate(clip)));
  const image = element("img");
  image.alt = "";
  image.loading = "lazy";
  image.src = "/web/clips/" + clip.id + "/thumbnail";
  image.onerror = () => { image.style.visibility = "hidden"; };
  const footer = element("div", undefined, "tileFooter");
  const text = element("div", undefined, "tileText");
  text.append(element("span", clip.title, "ellipsis"));
  if (clip.game) text.append(element("small", clip.game, "ellipsis"));
  const replies = element("button", undefined, "reaction");
  const likes = element("button", undefined, "reaction");
  const replyCount = element("span");
  const likeCount = element("span");
  const icon = element("span", undefined, "icon");
  replies.append(replyCount, element("span", undefined, "bubble"));
  likes.append(likeCount, icon);
  footer.append(text, replies, likes);
  button.append(header, image, footer, open);
  const update = () => {
    replyCount.textContent = clip.commentCount;
    likeCount.textContent = clip.likeCount;
    icon.textContent = clip.liked ? "♥" : "♡";
    icon.classList.toggle("liked", clip.liked);
    open.setAttribute("aria-label", clip.title + ", " + clip.member);
    replies.setAttribute("aria-label", "Open comments, " + clip.commentCount);
    likes.setAttribute("aria-label", clip.likeLocked ? likeNotice : "Toggle like, " + clip.likeCount);
    likes.title = clip.likeLocked ? likeNotice : "";
    likes.setAttribute("aria-pressed", clip.liked);
  };
  update();
  open.onclick = () => openClip(clip, update);
  replies.onclick = () => {
    openClip(clip, update, false);
    input.focus();
  };
  likes.onclick = async () => {
    if (clip.likeLocked) {
      status.textContent = likeNotice;
      return;
    }
    likes.disabled = true;
    try {
      const result = await requestDiscussion(clip, "PUT", { liked: !clip.liked });
      applyCounts(clip, result);
      update();
    } catch {
      status.textContent = "Couldn’t update this like. Try again.";
    } finally {
      likes.disabled = false;
    }
  };
  return button;
}

function showError(message, retry) {
  byId("error").textContent = message;
  byId("feedback").hidden = !message;
  byId("retry").hidden = !retry;
}

function updateControls() {
  heart.disabled = posting;
  heart.textContent = active.clip.liked ? "♥" : "♡";
  heart.setAttribute("aria-pressed", active.clip.liked);
  heart.setAttribute("aria-label", active.clip.likeLocked ? likeNotice : active.clip.liked ? "Unlike clip" : "Like clip");
  heart.title = active.clip.likeLocked ? likeNotice : "";
  input.readOnly = posting;
  post.disabled = posting || !input.value.trim();
  post.textContent = posting ? "Sending…" : "Post";
  byId("count").textContent = active.clip.commentCount;
}

function applyCounts(clip, result) {
  clip.liked = result.liked;
  clip.likeLocked = result.likeLocked;
  clip.likeCount = result.likedBy.length;
  clip.commentCount = result.comments.length;
}

function showDiscussion(result) {
  applyCounts(active.clip, result);
  active.update();
  updateControls();
  const names = result.likedBy.join(", ");
  byId("likedBy").textContent = "Liked by: " + (names || "No one yet");
  comments.replaceChildren();
  for (const item of result.comments) {
    const card = element("article");
    if (/^#[0-9a-f]{6}$/i.test(item.color)) card.style.setProperty("--identity", item.color);
    const row = element("div", undefined, "heading");
    row.append(element("b", item.member, "ellipsis"), element("time", new Date(item.posted).toLocaleString(undefined, {
      month: "short", day: "numeric", hour: "numeric", minute: "2-digit"
    })));
    card.append(row, element("p", item.text));
    if (item.deleteId) {
      const remove = element("button", "Delete", "deleteComment");
      remove.popover = "auto";
      card.append(remove);
      card.oncontextmenu = event => {
        event.preventDefault();
        if (posting) return;
        remove.showPopover();
        const { width, height } = remove.getBoundingClientRect();
        remove.style.left = Math.min(event.clientX, innerWidth - width) + "px";
        remove.style.top = Math.min(event.clientY, innerHeight - height) + "px";
        remove.focus();
      };
      remove.onclick = () => {
        remove.hidePopover();
        discussion("DELETE", item.deleteId);
      };
    }
    comments.append(card);
  }
  if (!result.comments.length) comments.append(element("p", "No comments yet.", "empty"));
}

async function requestDiscussion(clip, method, body, signal = AbortSignal.timeout(6500)) {
  const path = "/web/clips/" + clip.id + "/discussion";
  const hasBody = method === "POST" || method === "PUT";
  const response = await fetch(method === "DELETE" ? path + "/" + body : path, {
    method, signal,
    headers: hasBody ? { "Content-Type": "application/json" } : {},
    body: hasBody ? JSON.stringify(body) : undefined
  });
  if (response.status === 401) signedOut("Your session ended. Sign in again.");
  if (!response.ok) throw new Error();
  return response.json();
}

async function discussion(method = "GET", body) {
  const view = active;
  if (!view || posting) return;
  read?.abort();
  read = null;
  const controller = new AbortController();
  const write = method !== "GET";
  if (write) posting = true;
  else read = controller;
  updateControls();
  showError("");
  const timeout = setTimeout(() => controller.abort(), 6500);
  try {
    const result = await requestDiscussion(view.clip, method, body, controller.signal);
    if (view !== active && write) {
      applyCounts(view.clip, result);
      view.update();
      return;
    }
    if (view !== active || controller.signal.aborted) return;
    showDiscussion(result);
    if (method === "POST") {
      input.value = "";
      comments.scrollTop = comments.scrollHeight;
    }
  } catch {
    if (view === active && (write || read === controller)) {
      showError(method === "POST" ? "Post unconfirmed. Check comments before sending again."
        : method === "DELETE" ? "Couldn’t confirm deletion. Refresh comments."
        : "Couldn’t load the discussion.", true);
    }
  } finally {
    clearTimeout(timeout);
    if (read === controller) read = null;
    if (write) posting = false;
    if (active && write && active !== view) discussion();
    else if (active) updateControls();
  }
}

function openClip(clip, update, autoplay = true) {
  active = { clip, update };
  byId("title").textContent = clip.title;
  byId("date").textContent = sharedDate(clip);
  byId("poster").replaceChildren(person(clip));
  byId("game").textContent = clip.game || "";
  byId("game").className = "ellipsis";
  input.value = "";
  byId("likedBy").textContent = "";
  comments.replaceChildren(element("p", "Loading comments…", "empty"));
  video.poster = "/web/clips/" + clip.id + "/thumbnail";
  video.src = "/web/clips/" + clip.id;
  player.showModal();
  history.pushState({ clip: clip.id }, "");
  if (autoplay) video.play().catch(() => {});
  discussion();
}

async function refresh() {
  const response = await fetch("/web/clips", { signal: AbortSignal.timeout(10000) });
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

byId("reveal").onclick = () => {
  const code = byId("code");
  const visible = code.type === "password";
  code.type = visible ? "text" : "password";
  byId("reveal").textContent = visible ? "Hide" : "Show";
  byId("reveal").setAttribute("aria-label", visible ? "Hide Group Code" : "Show Group Code");
};
byId("logout").onclick = () => run(async () => {
  const response = await fetch("/web/session", { method: "DELETE" });
  if (!response.ok) throw new Error();
  signedOut();
});
byId("refresh").onclick = () => run(refresh);
byId("close").onclick = () => player.close();
window.addEventListener("popstate", () => { if (player.open) player.close(); });
player.onclose = () => {
  player.classList.remove("typing", "compact", "short");
  if (history.state?.clip) history.back();
  active = null;
  read?.abort();
  read = null;
  video.pause();
  video.removeAttribute("src");
  video.removeAttribute("poster");
  video.load();
};
heart.onclick = () => {
  if (active.clip.likeLocked) showError(likeNotice, false);
  else discussion("PUT", { liked: !active.clip.liked });
};
input.oninput = updateControls;
byId("composer").onsubmit = event => {
  event.preventDefault();
  if (input.value.trim()) discussion("POST", { text: input.value.trim() });
};
byId("retry").onclick = () => discussion();
video.onerror = () => {
  if (active && video.hasAttribute("src")) showError("Unable to play this clip. Reopen it to try again.", false);
};
if (new URLSearchParams(location.search).get("login") === "invalid") {
  history.replaceState(null, "", "/");
  signedOut("Check your Group Code and use a unique name from your group.");
} else {
  run(refresh);
}
