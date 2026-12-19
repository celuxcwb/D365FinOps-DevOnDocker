// D365FinOps DevOnDocker project site: language selector and VM cost simulator.
(function () {
  var html = document.documentElement;
  var lang = html.lang || 'en';
  var current = html.getAttribute('data-lang') || 'en';
  var base = html.getAttribute('data-base') || '';
  var folders = { en: '', pt: 'pt/', es: 'es/', nb: 'no/', ja: 'ja/', zh: 'zh/' };
  var key = 'd365fo-devondocker-lang';

  function store(v) { try { localStorage.setItem(key, v); } catch (e) { } }
  function stored() { try { return localStorage.getItem(key); } catch (e) { return null; } }

  // Language selector
  var select = document.getElementById('lang-select');
  if (select) {
    select.value = current;
    select.addEventListener('change', function () {
      store(select.value);
      location.href = base + folders[select.value] + location.hash;
    });
  }

  // First visit to the English root: follow the browser language once.
  if (current === 'en' && !stored()) {
    var nav = (navigator.languages && navigator.languages[0]) || navigator.language || '';
    nav = nav.toLowerCase();
    var pick = /^pt/.test(nav) ? 'pt' : /^es/.test(nav) ? 'es' : /^(nb|nn|no)/.test(nav) ? 'nb'
      : /^ja/.test(nav) ? 'ja' : /^zh/.test(nav) ? 'zh' : null;
    store(pick || 'en');
    if (pick) { location.replace(base + folders[pick] + location.hash); return; }
  }

  // VM cost simulator
  function $(id) { return document.getElementById(id); }
  if (!$('devs')) return;
  function money(n) { return 'US$ ' + Math.round(n).toLocaleString(lang); }
  function calc() {
    var d = +$('devs').value, c = +$('clients').value, h = +$('hours').value, r = +$('rate').value;
    $('o-devs').textContent = d; $('o-clients').textContent = c; $('o-hours').textContent = h;
    $('o-rate').textContent = r.toLocaleString(lang, { minimumFractionDigits: 2 });
    var vms = d * c, month = vms * h * r;
    $('r-vms').textContent = vms; $('r-month').textContent = money(month); $('r-year').textContent = money(month * 12);
  }
  ['devs', 'clients', 'hours', 'rate'].forEach(function (id) { $(id).addEventListener('input', calc); });
  calc();
})();
