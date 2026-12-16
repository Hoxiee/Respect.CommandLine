(() => {
  const root = document.documentElement;
  const storageKey = "respect-docs-theme";
  const toggle = document.getElementById("theme-toggle");

  const stored = (() => {
    try {
      return localStorage.getItem(storageKey);
    } catch {
      return null;
    }
  })();

  const systemPrefersDark = window.matchMedia
    ? window.matchMedia("(prefers-color-scheme: dark)")
    : null;

  function effectiveTheme() {
    if (root.dataset.theme === "dark" || root.dataset.theme === "light") {
      return root.dataset.theme;
    }

    return systemPrefersDark && systemPrefersDark.matches ? "dark" : "light";
  }

  function updateButton() {
    if (!toggle) {
      return;
    }

    const current = effectiveTheme();
    const next = current === "dark" ? "light" : "dark";
    toggle.setAttribute("aria-label", `Switch to ${next} theme`);
    toggle.title = `Switch to ${next} theme`;
    toggle.textContent = current === "dark" ? "Light" : "Dark";
  }

  if (toggle) {
    toggle.addEventListener("click", () => {
      const next = effectiveTheme() === "dark" ? "light" : "dark";
      root.dataset.theme = next;

      try {
        localStorage.setItem(storageKey, next);
      } catch {
        /* Storage can be unavailable in private contexts. */
      }

      updateButton();
    });
  }

  if (systemPrefersDark) {
    systemPrefersDark.addEventListener("change", updateButton);
  }

  updateButton();

  document.querySelectorAll(".prose pre").forEach((pre) => {
    const code = pre.querySelector("code");

    if (!code) {
      return;
    }

    const button = document.createElement("button");
    button.type = "button";
    button.className = "copy-button";
    button.textContent = "Copy";
    button.setAttribute("aria-label", "Copy code block");

    button.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText(code.textContent ?? "");
        button.textContent = "Copied";
        window.setTimeout(() => {
          button.textContent = "Copy";
        }, 1500);
      } catch {
        button.textContent = "Failed";
      }
    });

    pre.appendChild(button);
  });
})();
