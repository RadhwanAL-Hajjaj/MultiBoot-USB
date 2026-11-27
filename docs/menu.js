// Interactive replica of the MultiBoot GRUB menu (same structure the app's generated grub.cfg produces).
(() => {
  const tree = {
    items: [
      { label: "Windows", children: [
        { label: "Win11_24H2_English_x64.iso", boot: "Windows Setup" },
        { label: "Windows_Server_2025_x64.iso", boot: "Windows Setup" },
        { label: "Win10_22H2_English_x64.iso", boot: "Windows Setup" },
      ] },
      { label: "Linux", children: [
        { label: "ubuntu-24.04-desktop-amd64.iso", boot: "Ubuntu" },
        { label: "archlinux-x86_64.iso", boot: "Arch Linux" },
        { label: "debian-live-13-amd64-standard.iso", boot: "Debian" },
        { label: "Fedora-Workstation-Live-x86_64.iso", boot: "Fedora" },
      ] },
      { label: "Utilities", children: [ { label: "memtest86plus.iso", boot: "the utility" } ] },
      { label: "Antivirus", children: [] },
      { label: "Reboot", action: "Rebooting…" },
      { label: "Power off", action: "Powering off…" },
      { label: "UEFI firmware settings", action: "Opening firmware settings…" },
    ],
  };

  const menu = document.getElementById("menu");
  const status = document.getElementById("console-status");
  const consoleEl = document.getElementById("console");
  if (!menu || !consoleEl) return;

  const stack = [{ node: tree, index: 0 }];
  const current = () => stack[stack.length - 1];

  function render() {
    const { node, index } = current();
    menu.innerHTML = "";
    node.items.forEach((item, i) => {
      const li = document.createElement("li");
      li.setAttribute("role", "option");
      li.setAttribute("aria-selected", i === index ? "true" : "false");
      li.textContent = (i === index ? "*" : " ") + item.label;
      li.addEventListener("click", () => { current().index = i; render(); activate(); consoleEl.focus(); });
      menu.appendChild(li);
    });
    if (node.items.length === 0) {
      const li = document.createElement("li");
      li.textContent = " (no ISOs in this folder yet)";
      li.style.opacity = ".7";
      menu.appendChild(li);
    }
  }

  function activate() {
    const { node, index } = current();
    const item = node.items[index];
    if (!item) return;
    if (item.children) {
      stack.push({ node: { items: item.children }, index: 0 });
      status.textContent = `${item.label} — Esc to go back`;
      render();
    } else if (item.boot) {
      status.textContent = `Loading ${item.label} … starting ${item.boot}`;
    } else if (item.action) {
      status.textContent = item.action;
    }
  }

  function back() {
    if (stack.length > 1) { stack.pop(); status.textContent = ""; render(); }
  }

  consoleEl.addEventListener("keydown", (e) => {
    const c = current();
    const n = c.node.items.length;
    if (e.key === "ArrowDown") { if (n) c.index = (c.index + 1) % n; render(); e.preventDefault(); }
    else if (e.key === "ArrowUp") { if (n) c.index = (c.index - 1 + n) % n; render(); e.preventDefault(); }
    else if (e.key === "Enter" || e.key === "ArrowRight") { activate(); e.preventDefault(); }
    else if (e.key === "Escape" || e.key === "ArrowLeft" || e.key === "Backspace") { back(); e.preventDefault(); }
  });

  render();
})();
