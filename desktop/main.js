const { app, BrowserWindow, session, ipcMain, shell } = require('electron');
const path = require('path');
const { spawn } = require('child_process');
const readline = require('readline');

let win = null;
let helper = null;

function startHelper() {
  const exe = app.isPackaged
    ? path.join(process.resourcesPath, 'helper', 'AppMixer.exe')
    : path.join(__dirname, 'helper', 'bin', 'AppMixer.exe');
  try {
    helper = spawn(exe, [path.basename(process.execPath, '.exe')], { windowsHide: true });
  } catch (e) { helper = null; return; }
  helper.on('error', () => { helper = null; });
  helper.on('exit', () => { helper = null; });
  readline.createInterface({ input: helper.stdout }).on('line', (line) => {
    if (win && !win.isDestroyed()) win.webContents.send('apps', line);
  });
}

function stopHelper() {
  if (!helper) return;
  try { helper.stdin.write('{"cmd":"quit"}\n'); helper.stdin.end(); } catch (e) {}
}

app.whenReady().then(() => {
  const ok = ['media', 'midi', 'midiSysex', 'clipboard-sanitized-write'];
  session.defaultSession.setPermissionRequestHandler((wc, perm, cb) => cb(ok.includes(perm)));
  session.defaultSession.setPermissionCheckHandler((wc, perm) => ok.includes(perm));

  win = new BrowserWindow({
    width: 1440, height: 900, minWidth: 900, minHeight: 600,
    backgroundColor: '#0a0b0d', autoHideMenuBar: true, title: 'Virtual Mixer',
    webPreferences: {
      preload: path.join(__dirname, 'preload.js'),
      contextIsolation: true,
      backgroundThrottling: false
    }
  });
  win.webContents.setWindowOpenHandler(({ url }) => { shell.openExternal(url); return { action: 'deny' }; });
  win.loadFile(path.join(__dirname, 'index.html'));
  startHelper();
});

ipcMain.on('app-cmd', (e, o) => {
  if (helper && helper.stdin && helper.stdin.writable) {
    try { helper.stdin.write(JSON.stringify(o) + '\n'); } catch (err) {}
  }
});

app.on('before-quit', stopHelper);
app.on('window-all-closed', () => {
  stopHelper();
  setTimeout(() => app.quit(), 500);
});
