(function () {
    const key = "badgefed-workspace-theme";
    let preference;
    let currentTheme;
    try {
        preference = localStorage.getItem(key);
    } catch (error) {
        console.warn("Workspace theme preference could not be read.", error);
    }

    function applyTheme(theme) {
        currentTheme = theme;
        document.documentElement.dataset.workspaceTheme = theme;
        document.querySelectorAll("button[data-workspace-theme]").forEach(function (button) {
            const dark = theme === "dark";
            button.setAttribute("aria-label", dark ? "Switch to light mode" : "Switch to dark mode");
            button.setAttribute("title", dark ? "Switch to light mode" : "Switch to dark mode");
            button.innerHTML = dark
                ? '<i class="fas fa-sun" aria-hidden="true"></i><span>Light mode</span>'
                : '<i class="fas fa-moon" aria-hidden="true"></i><span>Dark mode</span>';
        });
    }

    applyTheme(preference === "dark" || preference === "light"
        ? preference
        : (matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light"));

    function closeMenu() {
        document.querySelectorAll("[data-workspace-menu]").forEach(function (button) {
            button.setAttribute("aria-expanded", "false");
            button.setAttribute("aria-label", "Open navigation");
        });
        document.querySelectorAll(".admin-shell").forEach(function (shell) {
            shell.classList.remove("workspace-menu-open");
        });
    }

    document.addEventListener("click", function (event) {
        const themeButton = event.target.closest("button[data-workspace-theme]");
        if (themeButton) {
            const theme = currentTheme === "dark" ? "light" : "dark";
            applyTheme(theme);
            try {
                localStorage.setItem(key, theme);
            } catch (error) {
                console.warn("Workspace theme preference could not be saved.", error);
            }
            return;
        }

        const menuButton = event.target.closest("[data-workspace-menu]");
        if (menuButton) {
            const shell = menuButton.closest(".admin-shell");
            const open = shell.classList.toggle("workspace-menu-open");
            menuButton.setAttribute("aria-expanded", String(open));
            menuButton.setAttribute("aria-label", open ? "Close navigation" : "Open navigation");
        } else if (event.target.closest(".workspace-sidebar a") || !event.target.closest(".workspace-sidebar")) {
            closeMenu();
        }
    });

    document.addEventListener("keydown", function (event) {
        if (event.key === "Escape") {
            const button = document.querySelector('[data-workspace-menu][aria-expanded="true"]');
            closeMenu();
            if (button) button.focus();
        }
    });

    function syncControls() {
        applyTheme(currentTheme);
    }
    document.addEventListener("DOMContentLoaded", function () {
        syncControls();
        if (window.Blazor) {
            Blazor.addEventListener("enhancedload", syncControls);
        }
    });
})();
