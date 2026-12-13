// Shared behavior for every ScriptRunner site page: copy buttons on code blocks and the theme toggle.
// Copy buttons
document.querySelectorAll('.copy').forEach(function (btn) {
  btn.addEventListener('click', function () {
    var text = btn.parentElement.querySelector('code').innerText;
    navigator.clipboard.writeText(text).then(function () {
      btn.textContent = 'Copied';
      setTimeout(function () { btn.textContent = 'Copy'; }, 1500);
    });
  });
});

// Theme toggle (remembered per browser)
var root = document.documentElement;
try {
  var saved = localStorage.getItem('sr-theme');
  if (saved) root.setAttribute('data-theme', saved);
} catch (e) {}
document.getElementById('theme-toggle').addEventListener('click', function () {
  var current = root.getAttribute('data-theme') ||
    (matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light');
  var next = current === 'dark' ? 'light' : 'dark';
  root.setAttribute('data-theme', next);
  try { localStorage.setItem('sr-theme', next); } catch (e) {}
});
