const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('DesktopMixer', {
  onApps: (cb) => ipcRenderer.on('apps', (e, line) => cb(line)),
  cmd: (o) => ipcRenderer.send('app-cmd', o)
});
