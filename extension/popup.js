chrome.runtime.sendMessage({ type: "status" }, (res) => {
  const on = !!(res && res.connected);
  document.getElementById("dot").className = "dot" + (on ? " on" : "");
  document.getElementById("state").textContent = on ? "Connected to Clicky" : "Not connected";
  document.getElementById("hint").textContent = on
    ? "Clicky can search Google and read pages in this Chrome."
    : "Open Clicky Local on this PC. The extension reconnects by itself.";
});
