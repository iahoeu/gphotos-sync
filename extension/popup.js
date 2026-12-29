function refresh() {
  chrome.runtime.sendMessage({ type: "getStatus" }, (res) => {
    const dot = document.getElementById("dot");
    const status = document.getElementById("status");
    const lastAction = document.getElementById("lastAction");
    if (!res) {
      dot.className = "dot";
      status.textContent = "Doplněk není aktivní";
      return;
    }
    dot.className = res.connected ? "dot ok" : "dot";
    status.textContent = res.connected ? "Připojeno k aplikaci" : "Čekám na aplikaci Google Photos Sync";
    lastAction.textContent = res.lastActionAt
      ? "Poslední příkaz: " + new Date(res.lastActionAt).toLocaleTimeString("cs-CZ")
      : "";
  });
}

document.getElementById("reconnect").addEventListener("click", () => {
  chrome.runtime.sendMessage({ type: "reconnect" }, () => {
    setTimeout(refresh, 400);
  });
});

refresh();
