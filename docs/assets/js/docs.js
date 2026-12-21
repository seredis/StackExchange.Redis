// Sidebar behaviour for the docs: a collapsible panel on desktop and an off-canvas
// drawer with a hamburger button on mobile. No dependencies, no build step.
(function () {
    "use strict";

    var body = document.body;
    var toggle = document.getElementById("docs-nav-toggle");
    var scrim = document.getElementById("docs-nav-scrim");
    var closeButton = document.getElementById("docs-nav-close");
    var openButton = document.getElementById("docs-nav-open");
    if (!toggle || !scrim || !closeButton || !openButton) return;

    var mobile = window.matchMedia("(max-width: 900px)");
    var storageKey = "seredis-docs-nav-collapsed";

    // The mobile drawer's state is docs-drawer-open on <body>. It must not share a class with any element:
    // it was once docs-nav-open, the desktop re-open button's class, which the mobile CSS hides, so opening
    // the drawer hid the whole page.

    try {
        if (window.localStorage.getItem(storageKey) === "true") body.classList.add("docs-nav-collapsed");
    } catch (e) { /* storage may be disabled; the toggle still works for this page */ }

    function sync() {
        var open = mobile.matches
            ? body.classList.contains("docs-drawer-open")
            : !body.classList.contains("docs-nav-collapsed");
        toggle.setAttribute("aria-expanded", open ? "true" : "false");
        openButton.setAttribute("aria-expanded", open ? "true" : "false");
    }

    function setCollapsed(collapsed) {
        body.classList.toggle("docs-nav-collapsed", collapsed);
        try { window.localStorage.setItem(storageKey, String(collapsed)); } catch (e) { /* ignore */ }
        sync();
    }

    toggle.addEventListener("click", function () {
        if (mobile.matches) {
            body.classList.toggle("docs-drawer-open");
            sync();
        } else {
            setCollapsed(!body.classList.contains("docs-nav-collapsed"));
        }
    });

    closeButton.addEventListener("click", function () { setCollapsed(true); });
    openButton.addEventListener("click", function () { setCollapsed(false); });

    function closeMobile() {
        body.classList.remove("docs-drawer-open");
        sync();
    }

    scrim.addEventListener("click", closeMobile);

    document.addEventListener("keydown", function (event) {
        if (event.key === "Escape" && body.classList.contains("docs-drawer-open")) {
            closeMobile();
            toggle.focus();
        }
    });

    var links = document.querySelectorAll(".docs-sidebar a");
    for (var i = 0; i < links.length; i++) {
        links[i].addEventListener("click", function () {
            if (mobile.matches) closeMobile();
        });
    }

    if (mobile.addEventListener) {
        mobile.addEventListener("change", function () {
            body.classList.remove("docs-drawer-open");
            sync();
        });
    }

    sync();
})();
