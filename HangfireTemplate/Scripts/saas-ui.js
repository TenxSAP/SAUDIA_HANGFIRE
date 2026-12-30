window.SaasUI = (function () {
  function esc(val) {
    if (val === null || val === undefined) return '';
    return String(val)
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;')
      .replace(/'/g, '&#39;');
  }

  function getToken() {
    var el = document.querySelector('input[name="__RequestVerificationToken"]');
    return el ? el.value : '';
  }

  async function apiGet(url) {
    var resp = await fetch(url, { credentials: 'same-origin', headers: { 'Accept': 'application/json' } });
    var data = await resp.json().catch(function () { return { ok: false, message: 'HTTP ' + resp.status }; });
    if (!resp.ok && data.ok === undefined) data.ok = false;
    return data;
  }

  async function apiPost(url, paramsObj) {
    var body = new URLSearchParams();
    var token = getToken();
    if (token) body.append('__RequestVerificationToken', token);
    if (paramsObj) {
      Object.keys(paramsObj).forEach(function (k) {
        var v = paramsObj[k];
        if (Array.isArray(v)) {
          v.forEach(function (item) { body.append(k, item); });
        } else if (v !== undefined && v !== null) {
          body.append(k, v);
        }
      });
    }
    var resp = await fetch(url, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8', 'Accept': 'application/json' },
      body: body.toString()
    });
    var data = await resp.json().catch(function () { return { ok: false, message: 'HTTP ' + resp.status }; });
    if (!resp.ok && data.ok === undefined) data.ok = false;
    return data;
  }

  function toast(message, type) {
    var stack = document.getElementById('toastStack');
    if (!stack) return;
    var el = document.createElement('div');
    el.className = 'toast toast-' + (type || 'info');
    el.textContent = message || '';
    stack.appendChild(el);
    setTimeout(function () { if (el.parentNode) el.parentNode.removeChild(el); }, 4500);
  }

  function openModal(title, bodyHtml, footerHtml) {
    var bg = document.getElementById('saasModal');
    if (!bg) return;
    document.getElementById('saasModalTitle').textContent = title || '';
    document.getElementById('saasModalBody').innerHTML = bodyHtml || '';
    document.getElementById('saasModalFooter').innerHTML = footerHtml || '<button type="button" class="btn" onclick="SaasUI.closeModal()">Close</button>';
    bg.classList.add('open');
    bg.setAttribute('aria-hidden', 'false');
    if (window.lucide) window.lucide.createIcons();
  }

  function closeModal() {
    var bg = document.getElementById('saasModal');
    if (!bg) return;
    bg.classList.remove('open');
    bg.setAttribute('aria-hidden', 'true');
  }

  function confirm(opts) {
    return new Promise(function (resolve) {
      var o = opts || {};
      var btnCls = o.danger ? 'btn-danger' : 'btn-primary';
      openModal(
        o.title || 'Confirm Action',
        '<p style="margin:0;">' + esc(o.message || 'Are you sure?') + '</p>',
        '<button type="button" class="btn" id="mdlCancelBtn">Cancel</button>' +
        '<button type="button" class="btn ' + btnCls + '" id="mdlOkBtn">' + esc(o.confirmText || 'Confirm') + '</button>'
      );
      document.getElementById('mdlCancelBtn').onclick = function () { closeModal(); resolve(false); };
      document.getElementById('mdlOkBtn').onclick = function () { closeModal(); resolve(true); };
    });
  }

  function toggleTheme() {
    var cur = document.documentElement.getAttribute('data-theme') === 'dark' ? 'dark' : 'light';
    var next = cur === 'dark' ? 'light' : 'dark';
    document.documentElement.setAttribute('data-theme', next);
    try { localStorage.setItem('hf_theme', next); } catch (e) {}
    var lbl = document.getElementById('themeLabel');
    if (lbl) lbl.textContent = next === 'dark' ? 'Dark' : 'Light';
  }

  function initShell(configStateUrl) {
    var shell = document.getElementById('appShell');
    var btn = document.getElementById('sidebarToggleBtn');
    var overlay = document.getElementById('sidebarOverlay');
    if (btn && shell) {
      btn.addEventListener('click', function () {
        if (window.innerWidth <= 960) shell.classList.toggle('mobile-open');
        else shell.classList.toggle('sidebar-collapsed');
      });
    }
    if (overlay && shell) {
      overlay.addEventListener('click', function () { shell.classList.remove('mobile-open'); });
    }
    var themeBtn = document.getElementById('themeToggleBtn');
    if (themeBtn) themeBtn.addEventListener('click', toggleTheme);
    var cur = document.documentElement.getAttribute('data-theme') === 'dark' ? 'dark' : 'light';
    var lbl = document.getElementById('themeLabel');
    if (lbl) lbl.textContent = cur === 'dark' ? 'Dark' : 'Light';

    document.addEventListener('keydown', function (e) {
      if (e.key === 'Escape') closeModal();
    });

    if (configStateUrl) {
      apiGet(configStateUrl).then(function (res) {
        if (!res || !res.ok || !res.state) return;
        var pill = document.getElementById('headerEnvBadge');
        if (pill) {
          var env = res.state.ActiveEnvironment || 'TEST';
          pill.textContent = env;
          pill.className = 'badge ' + (env === 'LIVE' ? 'badge-live' : 'badge-test');
        }
      });
    }
    if (window.lucide) window.lucide.createIcons();
  }

  return {
    esc: esc,
    apiGet: apiGet,
    apiPost: apiPost,
    toast: toast,
    openModal: openModal,
    closeModal: closeModal,
    confirm: confirm,
    toggleTheme: toggleTheme,
    initShell: initShell
  };
})();
