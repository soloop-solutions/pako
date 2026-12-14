import { contextBridge, ipcRenderer } from 'electron'
import type { DesktopBridge, DesktopSyncBridge, DesktopTillNetworkBridge } from '@pako/shared'
import { IPC } from './ipcChannels'

const bridge: DesktopBridge & DesktopTillNetworkBridge & DesktopSyncBridge = {
  isDesktop: true,
  version: ipcRenderer.sendSync(IPC.version) as string,
  backupNow: () => ipcRenderer.invoke(IPC.backupNow),
  listBackups: () => ipcRenderer.invoke(IPC.listBackups),
  restoreFromFile: () => ipcRenderer.invoke(IPC.restoreFromFile),
  chooseBackupDir: () => ipcRenderer.invoke(IPC.chooseBackupDir),
  getBackupSettings: () => ipcRenderer.invoke(IPC.getBackupSettings),
  openLogFolder: () => ipcRenderer.invoke(IPC.openLogFolder),
  getTillNetwork: () => ipcRenderer.invoke(IPC.getTillNetwork),
  setTillNetwork: (settings) => ipcRenderer.invoke(IPC.setTillNetwork, settings),
  syncPair: (cloudUrl, code, localCompanyId) => ipcRenderer.invoke(IPC.syncPair, cloudUrl, code, localCompanyId),
  syncUnpair: () => ipcRenderer.invoke(IPC.syncUnpair),
  syncStatus: () => ipcRenderer.invoke(IPC.syncStatus),
}

contextBridge.exposeInMainWorld('pakoDesktop', bridge)
