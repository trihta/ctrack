(async () => {
  const who = document.getElementById('who');
  const me = await fetch('/api/me', { credentials: 'same-origin' });
  if (me.status === 401) { who.textContent = 'Not signed in.'; document.getElementById('login').hidden = false; return; }
  if (!me.ok) { who.textContent = 'API not reachable (' + me.status + ').'; return; }
  const user = await me.json();
  who.textContent = 'Signed in as ' + user.name + ' (' + user.email + ').';
  const acc = await fetch('/api/accounts', { credentials: 'same-origin' });
  const pre = document.getElementById('accounts');
  pre.textContent = JSON.stringify(await acc.json(), null, 2);
  pre.hidden = false;
})();
