(() => {
  if (window.__gphotosSyncContentLoaded) return;
  window.__gphotosSyncContentLoaded = true;

  function isVisible(el) {
    return el && el.offsetParent !== null && el.getBoundingClientRect().width > 0;
  }

  function clip(text, maxLen) {
    return (text || "").replace(/\s+/g, " ").trim().slice(0, maxLen);
  }

  function probeLogin() {
    const url = location.href || "";
    const hasPhotos = document.querySelectorAll('a[href*="/photo/"], a[href*="photo/"]').length > 0;
    const hasAccountControl =
      document.querySelector('a[aria-label*="Google"][href*="SignOutOptions"]') !== null ||
      document.querySelector('a[aria-label*="Google"][aria-label*="@"]') !== null ||
      document.querySelector('button[aria-label*="Google"][aria-label*="@"]') !== null ||
      document.querySelector('a[href*="accounts.google.com/SignOutOptions"]') !== null ||
      document.querySelector('img[src*="googleusercontent.com/ogw/"]') !== null;

    const hasSignInBtn = Array.from(document.querySelectorAll("a, button"))
      .some((el) => /^(Přihlásit se|Sign in|Přejít do Fotek Google|Go to Google Photos)$/i.test((el.innerText || "").trim()));

    if (hasSignInBtn && !hasPhotos) {
      return { loggedIn: false, hasSignInBtn: true, email: "", url };
    }

    let email = "";
    const emailRegex = /([a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,})/;
    const accountEls = Array.from(document.querySelectorAll('a[aria-label*="@"], button[aria-label*="@"], div[aria-label*="@"], [data-email]'));
    for (const el of accountEls) {
      const dataEmail = el.getAttribute("data-email") || "";
      if (emailRegex.test(dataEmail)) {
        email = dataEmail.match(emailRegex)[1];
        break;
      }
      const aria = el.getAttribute("aria-label") || "";
      const m = aria.match(emailRegex);
      if (m) {
        email = m[1];
        break;
      }
    }

    if (!email) {
      const scripts = Array.from(document.querySelectorAll("script"));
      for (const s of scripts) {
        const txt = s.textContent || "";
        if (txt.includes("WIZ_global_data") || txt.includes("AF_initDataCallback")) {
          const m = txt.match(/"([a-zA-Z0-9._%+-]+@(?:gmail\.com|googlemail\.com|[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}))"/);
          if (m && !m[1].endsWith(".gserviceaccount.com")) {
            email = m[1];
            break;
          }
        }
      }
    }

    // Důležité: pouhý prázdný c-wiz shell bez fotek a bez ověřeného účtu NENÍ důkaz přihlášení
    // (dříve způsoboval falešně pozitivní stav i při vypršelé relaci).
    const loggedIn = !!(hasPhotos || (hasAccountControl && email) || (hasAccountControl && document.querySelector("c-wiz") !== null));
    return {
      loggedIn,
      hasSignInBtn,
      email: email || "",
      url
    };
  }

  function chooserDetect() {
    const hasPasswordInput = Array.from(document.querySelectorAll('input[type="password"]')).some(isVisible);
    if (hasPasswordInput) {
      return { state: "REQUIRES_PASSWORD", accounts: [] };
    }

    const tiles = Array.from(document.querySelectorAll("[data-identifier], [data-email]")).filter(isVisible);
    if (tiles.length === 0) {
      const hasEmailInput = Array.from(document.querySelectorAll('input[type="email"], input[name="identifier"]')).some(isVisible);
      return { state: hasEmailInput ? "REQUIRES_IDENTIFIER" : "REDIRECTING", accounts: [] };
    }

    const accounts = tiles
      .map((el) => ({
        email: (el.getAttribute("data-identifier") || el.getAttribute("data-email") || "").trim(),
        text: clip(el.innerText || el.textContent, 160)
      }))
      .filter((x) => x.email.includes("@"));

    return { state: "ACCOUNT_CHOOSER", accounts };
  }

  function chooserClick(args) {
    const target = ((args && args.email) || "").trim().toLowerCase();
    if (!target) return false;
    const tiles = Array.from(document.querySelectorAll("[data-identifier], [data-email]"));
    for (const el of tiles) {
      const em = (el.getAttribute("data-identifier") || el.getAttribute("data-email") || "").trim().toLowerCase();
      if (em === target) {
        const clickable = el.querySelector('[role="link"], [role="button"], div[tabindex]') || el;
        clickable.click();
        return true;
      }
    }
    return false;
  }

  function checkEmptyLibrary() {
    const txt = document.body ? document.body.innerText || "" : "";
    const hasShell = document.querySelector("c-wiz") !== null && document.querySelector('[role="main"]') !== null;
    const isExplicitEmpty = /Žádné fotky|Zatím žádné fotky|No photos|Ready to add some photos/i.test(txt);
    return !!(hasShell && isExplicitEmpty);
  }

  function wakeGrid() {
    window.dispatchEvent(new Event("resize"));
    window.dispatchEvent(new Event("focus"));
    document.dispatchEvent(new Event("visibilitychange"));
    return true;
  }

  function countAnchors() {
    return document.querySelectorAll('a[href*="/photo/"], a[href*="photo/"]').length;
  }

  function nudgeScroll() {
    window.scrollBy(0, 120);
    window.scrollBy(0, -120);
    return true;
  }

  function extractAnchors() {
    const results = [];
    const seen = new Set();

    function addEntry(hrefOrKey, label, isVid, dateHint) {
      let key = "";
      const idx = hrefOrKey.indexOf("/photo/");
      if (idx >= 0) {
        key = hrefOrKey.substring(idx + 7).split(/[?#/]/)[0].trim();
      } else if (/^AF1Qip[A-Za-z0-9_-]{20,}$/.test(hrefOrKey)) {
        key = hrefOrKey;
      }
      if (!key || key.length < 15 || seen.has(key)) return;
      seen.add(key);
      results.push({
        key,
        label: label || "",
        isVid: !!isVid,
        dateHint: dateHint || ""
      });
    }

    function queryAllDeep(root) {
      const anchors = root.querySelectorAll ? Array.from(root.querySelectorAll('a[href*="photo/"]')) : [];
      for (const a of anchors) {
        const href = a.getAttribute("href") || a.href || "";
        if (href.includes("/album/") && !href.includes("/photo/")) continue;

        let label = a.getAttribute("aria-label") || "";
        if (!label) {
          const img = a.querySelector("img[alt], [aria-label]");
          if (img) label = img.getAttribute("aria-label") || img.getAttribute("alt") || "";
        }

        let dateHint = "";
        let parent = a.parentElement;
        for (let depth = 0; depth < 7 && parent; depth++) {
          const prev = parent.previousElementSibling;
          if (prev) {
            const hTxt = (prev.innerText || "").trim().split("\n")[0];
            if (hTxt && hTxt.length < 40) {
              dateHint = hTxt;
              break;
            }
          }
          parent = parent.parentElement;
        }

        const isVid =
          /video|videa|přehrát|play/i.test(label) ||
          a.querySelector('[aria-label*="Video"], [aria-label*="video"], [data-is-video="true"]') !== null;

        addEntry(href, label, isVid, dateHint);
      }

      const allEls = root.querySelectorAll ? root.querySelectorAll("*") : [];
      for (const el of allEls) {
        if (el.shadowRoot) {
          queryAllDeep(el.shadowRoot);
        }
      }
    }

    queryAllDeep(document);

    if (results.length === 0) {
      const scripts = Array.from(document.querySelectorAll("script"));
      const keyRegex = /"(AF1Qip[A-Za-z0-9_-]{22,80})"/g;
      for (const s of scripts) {
        const txt = s.textContent || "";
        if (!txt.includes("AF1Qip")) continue;
        let m;
        while ((m = keyRegex.exec(txt)) !== null) {
          addEntry(m[1], "", false, "");
        }
      }
    }

    return results;
  }

  function scrollDown() {
    window.scrollBy(0, 1200);
    if (document.scrollingElement) document.scrollingElement.scrollTop += 1200;
    const all = Array.from(document.querySelectorAll('c-wiz, main, [role="main"], div'));
    for (const el of all) {
      if (el.scrollHeight > el.clientHeight + 80 && el.clientHeight > 200) {
        const style = window.getComputedStyle(el);
        if (style.overflowY === "auto" || style.overflowY === "scroll" || el.tagName === "C-WIZ") {
          el.scrollTop += 1200;
        }
      }
    }
    return true;
  }

  function checkEndOfTimelineState() {
    const spinners = Array.from(document.querySelectorAll('[role="progressbar"], [aria-busy="true"]'))
      .filter((el) => el.offsetParent !== null && el.getBoundingClientRect().height > 0);
    const hasActiveSpinner = spinners.length > 0;

    let maxScrollHeight = document.scrollingElement ? document.scrollingElement.scrollHeight : 0;
    let reachedBottom = true;

    const all = Array.from(document.querySelectorAll('c-wiz, main, [role="main"], div'));
    for (const el of all) {
      if (el.scrollHeight > el.clientHeight + 80 && el.clientHeight > 200) {
        const style = window.getComputedStyle(el);
        if (style.overflowY === "auto" || style.overflowY === "scroll" || el.tagName === "C-WIZ") {
          if (el.scrollHeight > maxScrollHeight) maxScrollHeight = el.scrollHeight;
          if (el.scrollTop + el.clientHeight < el.scrollHeight - 120) reachedBottom = false;
        }
      }
    }

    const anchors = document.querySelectorAll('a[href*="photo/"]');
    const lastHref = anchors.length > 0 ? anchors[anchors.length - 1].getAttribute("href") || "" : "";

    return { hasActiveSpinner, reachedBottom, maxScrollHeight, lastHref };
  }

  function clickTrash(args) {
    const expectedKey = (args && args.mediaKey) || "";
    const path = window.location.pathname || "";
    if (expectedKey && !path.endsWith("/photo/" + expectedKey) && !path.includes("/photo/" + expectedKey + "/")) {
      return "ERR_URL_CHANGED";
    }

    const selectors = [
      'button[aria-label="Smazat"]',
      'button[aria-label="Přesunout do koše"]',
      'button[aria-label="Delete"]',
      'button[aria-label="Move to trash"]',
      'button[aria-label="Move to bin"]',
      'button[aria-label*="Smazat"]',
      'button[aria-label*="Přesunout do koše"]',
      'button[aria-label*="Delete"]',
      'button[aria-label*="Move to trash"]',
      'button[aria-label*="Move to bin"]',
      "[data-delete-origin] button",
      'div[role="button"][aria-label="Smazat"]',
      'div[role="button"][aria-label="Delete"]'
    ];

    for (const sel of selectors) {
      const btns = Array.from(document.querySelectorAll(sel)).filter(
        (b) =>
          isVisible(b) &&
          b.getBoundingClientRect().top >= 0 &&
          b.getBoundingClientRect().top < 160 &&
          !b.closest('[role="dialog"], [role="alertdialog"]')
      );
      if (btns.length >= 1) {
        btns[btns.length - 1].click();
        return "CLICKED";
      }
    }
    return "ERR_NO_TRASH_BUTTON";
  }

  function confirmTrash(args) {
    const expectedKey = (args && args.mediaKey) || "";
    const path = window.location.pathname || "";
    if (expectedKey && !path.endsWith("/photo/" + expectedKey) && !path.includes("/photo/" + expectedKey + "/")) {
      return "ERR_URL_CHANGED";
    }

    const dialogs = Array.from(document.querySelectorAll('[role="dialog"], [role="alertdialog"], .VfPpkd-P5QLlc'))
      .filter((d) => d.offsetParent !== null || d.getBoundingClientRect().width > 0);

    for (const dlg of dialogs) {
      const buttons = Array.from(dlg.querySelectorAll('button, [role="button"]')).filter(isVisible);
      const confirmBtn =
        buttons.find((b) => {
          const t = clip(b.innerText || b.textContent || b.getAttribute("aria-label"), 100);
          return /^(Přesunout do koše|Smazat|Move to trash|Move to bin|Delete|Rozumím,\s*pokračovat|Rozumím|Pokračovat|Got it,\s*continue|Got it|Continue)$/i.test(t);
        }) || dlg.querySelector('button[data-mdc-dialog-action="ok"], button[data-mdc-dialog-action="accept"]');

      if (confirmBtn) {
        const btnText = clip(confirmBtn.innerText || confirmBtn.textContent || confirmBtn.getAttribute("aria-label"), 100);
        confirmBtn.click();
        const isPolicy = /^(Rozumím|Pokračovat|Got it|Continue)/i.test(btnText);
        return isPolicy ? "CONFIRMED_POLICY" : "CONFIRMED";
      }
    }
    return dialogs.length > 0 ? "WAITING_WITH_DIALOG" : "WAITING_NO_DIALOG";
  }

  function verifyTrash(args) {
    const expectedKey = (args && args.mediaKey) || "";
    const path = window.location.pathname || "";
    const urlChangedAway = expectedKey ? !path.includes(expectedKey) : false;

    const bodyText = document.body ? document.body.innerText || "" : "";
    const live = Array.from(document.querySelectorAll('[role="status"], [role="alert"], [aria-live]'))
      .map((el) => (el.innerText || el.textContent || "").trim())
      .join(" | ");
    const toastRe = /Přesunut[oaáy]? do koše|přesunut[oaáy]? do koše|Moved to (the )?(trash|bin)/i;
    const hasTrashToast = toastRe.test(bodyText) || toastRe.test(live);
    const hasErrorToast = /Nelze přesunout do koše|Chyba při mazání|Can't move to trash|Couldn't delete/i.test(bodyText);

    return { urlChangedAway, hasTrashToast, hasErrorToast };
  }

  function subConfirmTrash() {
    const dialogs = Array.from(document.querySelectorAll('[role="dialog"], [role="alertdialog"], .VfPpkd-P5QLlc'))
      .filter((d) => d.offsetParent !== null || d.getBoundingClientRect().width > 0);
    for (const dlg of dialogs) {
      const buttons = Array.from(dlg.querySelectorAll('button, [role="button"]')).filter(isVisible);
      const confirmBtn =
        buttons.find((b) => {
          const t = clip(b.innerText || b.textContent || b.getAttribute("aria-label"), 100);
          return /^(Přesunout do koše|Smazat|Move to trash|Move to bin|Delete|Rozumím,\s*pokračovat|Rozumím|Pokračovat|Got it,\s*continue|Got it|Continue)$/i.test(t);
        }) || dlg.querySelector('button[data-mdc-dialog-action="ok"], button[data-mdc-dialog-action="accept"]');
      if (confirmBtn) {
        confirmBtn.click();
        return "CONFIRMED";
      }
    }
    return "WAITING";
  }

  function captureTrashDiagnostics() {
    const live = Array.from(document.querySelectorAll('[role="status"], [role="alert"], [aria-live]'))
      .map((el) => clip(el.innerText || el.textContent, 120))
      .filter((t) => t)
      .slice(0, 6);
    const dialogs = Array.from(document.querySelectorAll('[role="dialog"], [role="alertdialog"]'))
      .filter(isVisible)
      .map((el) => clip(el.innerText, 160))
      .slice(0, 3);
    const buttons = Array.from(document.querySelectorAll('button, [role="button"]'))
      .filter(isVisible)
      .map((b) => clip((b.getAttribute("aria-label") || "") + (b.innerText ? " / " + b.innerText : ""), 50))
      .filter((t) => t && !t.includes("@"))
      .slice(0, 30);
    const body = document.body ? document.body.innerText || "" : "";
    const kos = [];
    const re = /.{0,40}(koš|trash|bin)\S*.{0,40}/gi;
    let m;
    while ((m = re.exec(body)) !== null && kos.length < 5) kos.push(clip(m[0], 90));
    return {
      url: location.href,
      title: document.title,
      live,
      dialogs,
      buttons,
      kosTexts: kos
    };
  }

  function getTrashState() {
    const path = window.location.pathname || "";
    const labels = Array.from(document.querySelectorAll('button, [role="button"]'))
      .filter(isVisible)
      .map((b) => clip((b.getAttribute("aria-label") || "") + " " + (b.innerText || ""), 200))
      .filter((t) => t);
    return { inTrashPath: path.includes("/trash"), labels };
  }

  function checkPhotoUnavailable() {
    const hasViewerOrDelete =
      document.querySelector(
        'img[src*="googleusercontent.com"]:not([src*="/a/"]), video, ' +
        'button[aria-label*="Smazat"], button[aria-label*="Přesunout do koše"], ' +
        'button[aria-label*="Delete"], button[aria-label*="Move to trash"]'
      ) !== null;

    const headings = Array.from(document.querySelectorAll('h1, h2, [role="heading"], .error-code, p'))
      .slice(0, 10)
      .map((el) => (el.innerText || "").trim())
      .join(" | ");

    return {
      url: window.location.href || "",
      title: document.title || "",
      headings,
      hasViewerOrDelete
    };
  }

  function triggerShiftD() {
    const target = document.activeElement || document.body;
    for (const type of ["keydown", "keypress", "keyup"]) {
      target.dispatchEvent(
        new KeyboardEvent(type, {
          key: "D",
          code: "KeyD",
          keyCode: 68,
          which: 68,
          shiftKey: true,
          bubbles: true,
          cancelable: true
        })
      );
    }
    return true;
  }

  function openMoreMenu() {
    const moreBtns = Array.from(
      document.querySelectorAll(
        'button[aria-label*="Další možnosti"], button[aria-label*="More options"], ' +
        'div[role="button"][aria-label*="Další možnosti"], div[role="button"][aria-label*="More options"]'
      )
    ).filter(isVisible);

    if (moreBtns.length > 0) {
      moreBtns[moreBtns.length - 1].click();
      return true;
    }
    return false;
  }

  function clickDownloadMenuItem() {
    const items = Array.from(document.querySelectorAll('[role="menuitem"], [role="option"], li, button, a')).filter(isVisible);
    const dl = items.find((el) => {
      const txt = (el.innerText || el.getAttribute("aria-label") || "").trim();
      return /^(Stáhnout|Download)(\b|\s|Shift)/i.test(txt) || /Stáhnout originál|Download original/i.test(txt);
    });
    if (dl) {
      dl.click();
      return true;
    }
    return false;
  }

  function captureDownloadDiagnostics() {
    const imgs = Array.from(document.querySelectorAll('img[src*="googleusercontent.com"]'));
    const moreBtns = Array.from(
      document.querySelectorAll(
        'button[aria-label*="Další možnosti"], button[aria-label*="More options"], ' +
        'div[role="button"][aria-label*="Další možnosti"], div[role="button"][aria-label*="More options"]'
      )
    ).map((b) => ({
      tag: b.tagName,
      vis: isVisible(b),
      w: Math.round(b.getBoundingClientRect().width),
      label: (b.getAttribute("aria-label") || "").slice(0, 40)
    }));
    const menuItems = Array.from(document.querySelectorAll('[role="menuitem"]'))
      .filter(isVisible)
      .map((el) => clip(el.innerText || el.getAttribute("aria-label"), 40))
      .slice(0, 10);
    return {
      url: location.href.split("?")[0],
      vw: window.innerWidth,
      vh: window.innerHeight,
      focus: document.hasFocus(),
      imgCount: imgs.length,
      imgSample: imgs.slice(0, 3).map((i) => ({
        w: i.naturalWidth,
        h: i.naturalHeight,
        hasEqS: i.src.includes("=s"),
        hasA: i.src.includes("/a/")
      })),
      moreBtns,
      menuItems
    };
  }

  function getDirectDownloadUrl(args) {
    const wantVideo = !!(args && args.isVideo);
    const suffix = wantVideo ? "=dv" : "=d";

    if (wantVideo) {
      const vid = document.querySelector('video[src*="googleusercontent.com"], video source[src*="googleusercontent.com"]');
      if (vid && vid.src) return vid.src;
    }

    const imgs = Array.from(document.querySelectorAll('img[src*="googleusercontent.com"]'))
      .filter((img) => img.src && !img.src.includes("/a/") && !/=s\d{1,3}(-|$)/.test(img.src))
      .sort(
        (a, b) =>
          (b.naturalWidth * b.naturalHeight || b.clientWidth * b.clientHeight) -
          (a.naturalWidth * a.naturalHeight || a.clientWidth * a.clientHeight)
      );

    if (imgs.length > 0) {
      const baseUrl = imgs[0].src.split("=")[0];
      return baseUrl + suffix;
    }
    return "";
  }

  const handlers = {
    probeLogin,
    chooserDetect,
    chooserClick,
    checkEmptyLibrary,
    wakeGrid,
    countAnchors,
    nudgeScroll,
    extractAnchors,
    scrollDown,
    checkEndOfTimelineState,
    clickTrash,
    confirmTrash,
    verifyTrash,
    subConfirmTrash,
    captureTrashDiagnostics,
    getTrashState,
    checkPhotoUnavailable,
    triggerShiftD,
    openMoreMenu,
    clickDownloadMenuItem,
    captureDownloadDiagnostics,
    getDirectDownloadUrl
  };

  chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (!msg || msg.type !== "action") return false;
    const fn = handlers[msg.name];
    if (!fn) {
      sendResponse({ __error: "Unknown action: " + msg.name });
      return true;
    }
    try {
      const result = fn(msg.args || {});
      sendResponse(result);
    } catch (err) {
      sendResponse({ __error: err && err.message ? err.message : String(err) });
    }
    return true;
  });
})();
