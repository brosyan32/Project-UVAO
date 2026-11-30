// The browser forwards Media Session artwork to Windows along with playback state.
function updateArtwork() {
  const session = navigator.mediaSession;
  if (!session || !document.querySelector("video") || document.querySelector(".ad-showing")) return;
  const url = new URL(location.href);
  const video = url.searchParams.get("v") ?? url.pathname.match(/^\/shorts\/([^/]+)/)?.[1];
  if (!video || !/^[\w-]{11}$/.test(video)) return;
  const meta = session.metadata ?? new MediaMetadata({
    title: document.title.replace(/\s*-\s*YouTube(?: Music)?$/, "")
  });
  const thumb = "https://i.ytimg.com/vi/" + video + "/hqdefault.jpg";
  if (meta.artwork.some(a => a.src === thumb)) return;
  if (location.hostname === "music.youtube.com" && meta.artwork.some(a =>
      /googleusercontent\.com|ggpht\.com/.test(new URL(a.src, location.href).hostname))) return;
  meta.artwork = [{src: thumb, sizes: "480x360", type: "image/jpeg"}];
  if (session.metadata !== meta) session.metadata = meta;
}
document.addEventListener("playing", updateArtwork, true);
document.addEventListener("yt-navigate-finish", updateArtwork);
setInterval(updateArtwork, 2500);
