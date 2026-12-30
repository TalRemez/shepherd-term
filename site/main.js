// Shepherd Term landing page: copy buttons and the hero video. No tracking, no network calls.
(function () {
  "use strict";

  // Copy buttons on code blocks.
  var status = document.getElementById("copy-status");
  function announce(msg) { if (status) { status.textContent = ""; setTimeout(function () { status.textContent = msg; }, 30); } }
  function fallbackCopy(text) {
    var ta = document.createElement("textarea");
    ta.value = text; ta.setAttribute("readonly", ""); ta.className = "sr-only";
    document.body.appendChild(ta); ta.select();
    var ok = false;
    try { ok = document.execCommand("copy"); } catch (e) { ok = false; }
    document.body.removeChild(ta);
    return ok ? Promise.resolve() : Promise.reject();
  }
  document.querySelectorAll(".code").forEach(function (block) {
    var pre = block.querySelector("pre");
    if (!pre) return;
    var btn = document.createElement("button");
    btn.type = "button"; btn.className = "copy"; btn.textContent = "Copy";
    btn.setAttribute("aria-label", "Copy " + (block.getAttribute("data-label") || "command"));
    btn.addEventListener("click", function () {
      // Prompt markers (.p) are decoration, not part of the command.
      var clone = pre.cloneNode(true);
      clone.querySelectorAll(".p").forEach(function (p) { p.remove(); });
      var text = clone.textContent.replace(/\s+$/, "");
      var p = navigator.clipboard && window.isSecureContext ? navigator.clipboard.writeText(text) : fallbackCopy(text);
      p.then(function () { btn.textContent = "Copied ✓"; announce("Copied to clipboard"); },
             function () { btn.textContent = "Press Ctrl+C"; announce("Copy failed; select the text and press Ctrl+C"); });
      setTimeout(function () { btn.textContent = "Copy"; }, 2000);
    });
    block.appendChild(btn);
  });

  // Hero video: show the poster image if the teaser is missing; respect reduced motion; pause button.
  var video = document.getElementById("teaser");
  var toggle = document.getElementById("teaser-toggle");
  if (!video) return;
  var source = video.querySelector("source");

  function useImage() {
    if (!video.parentNode) return;
    var img = document.createElement("img");
    img.src = video.getAttribute("poster");
    img.alt = video.getAttribute("aria-label") || "";
    img.width = 960; img.height = 540;
    video.parentNode.replaceChild(img, video);
    if (toggle) toggle.hidden = true;
  }
  if (source) source.addEventListener("error", useImage);
  video.addEventListener("error", useImage);
  if (video.networkState === 3 /* NETWORK_NO_SOURCE */) useImage();

  var reduce = window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)");
  function label() { if (toggle) toggle.textContent = video.paused ? "▶ Play" : "❚❚ Pause"; }
  if (reduce && reduce.matches) { video.removeAttribute("autoplay"); video.pause(); }
  video.addEventListener("playing", function () { if (toggle) toggle.hidden = false; label(); });
  video.addEventListener("pause", label);
  video.addEventListener("loadeddata", function () { if (toggle) toggle.hidden = false; label(); });
  if (toggle) toggle.addEventListener("click", function () {
    if (video.paused) { var p = video.play(); if (p && p.catch) p.catch(function () {}); } else { video.pause(); }
  });
})();
