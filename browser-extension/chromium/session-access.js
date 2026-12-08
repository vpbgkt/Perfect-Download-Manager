"use strict";

// The "Use my browser sign-in for downloads" option, shared by the settings page, the popup and the
// setup page.
//
// It is nothing but two optional permissions (see manifest.json): "cookies", and access to http/https
// sites, which chrome.cookies needs to return a site's cookies. The on/off state therefore lives in
// Chrome's permission store, not in extension storage, so it can never disagree with what the browser
// actually allows, and the user can also revoke it from chrome://extensions.
//
// chrome.permissions.request() must run in response to a click on an extension page; it cannot be
// raised from the background worker.
(function () {
  const PERMISSIONS = { permissions: ["cookies"], origins: ["http://*/*", "https://*/*"] };

  window.PDMSessionAccess = {
    /** Resolves to true when sign-in forwarding is on. */
    query() {
      return chrome.permissions.contains(PERMISSIONS).catch(() => false);
    },
    /** Asks Chrome for the permissions. Resolves to true when the user allowed them. */
    request() {
      return chrome.permissions.request(PERMISSIONS).catch(() => false);
    },
    /** Gives the permissions back. */
    revoke() {
      return chrome.permissions.remove(PERMISSIONS).catch(() => false);
    },
    /** Calls `listener` whenever the permissions change (here or on chrome://extensions). */
    onChange(listener) {
      chrome.permissions.onAdded.addListener(listener);
      chrome.permissions.onRemoved.addListener(listener);
    }
  };
})();
