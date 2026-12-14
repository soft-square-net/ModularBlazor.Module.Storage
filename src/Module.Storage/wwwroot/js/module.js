// Storage's browser helpers, loaded by the module host while the module is active (js/module.js is the entry script
// modules get without declaring Scripts).
//
// storageOffice.connect: the office editor's messages (WOPI PostMessage). The editor, in a frame, tells its host page
// what the host does itself: Collabora hands "Save As" to the host (UI_SaveAs) once the host said it listens
// (Host_PostmessageReady), reports the file's new name after a Save As or a rename, and asks to close. Messages are
// JSON strings { MessageId, SendTime, Values }, accepted only from the frame and the editor's origin.

function connect(frame, origin, dotnet) {
  const post = (id, values) => frame.contentWindow?.postMessage(JSON.stringify({ MessageId: id, SendTime: Date.now(), Values: values ?? {} }), origin);
  const call = (method, ...args) => dotnet.invokeMethodAsync(method, ...args).catch(() => { });
  // The document's name as the editor last reported it (Doc_Title). CODE reports a rename only as a new title (no
  // File_Rename), so a title that changes, other than after a Save As, is a rename. The first title is the opened name.
  let name;

  const received = event => {
    if (event.source !== frame.contentWindow || event.origin !== origin) return;
    let message;
    try { message = typeof event.data === 'string' ? JSON.parse(event.data) : event.data; } catch { return; }
    const values = message?.Values ?? {};
    switch (message?.MessageId) {
      case 'App_LoadingStatus':
        if (values.Status === 'Frame_Ready' || values.Status === 'Document_Loaded') post('Host_PostmessageReady');
        // The window's load timeout follows these.
        if (typeof values.Status === 'string') call('OnOfficeLoading', values.Status);
        break;
      case 'UI_SaveAs':
        call('OnOfficeSaveAs', typeof values.format === 'string' ? values.format : null);
        break;
      case 'Action_Save_Resp':
        if (values.success && typeof values.fileName === 'string') {
          name = values.fileName;
          call('OnOfficeSavedAs', values.fileName);
        }
        else if (values.success && values.result === 'exportas') call('OnOfficeExported'); // a copy (Export as PDF): the editor stays
        else if (values.success === false) call('OnOfficeSaveFailed', typeof values.result === 'string' ? values.result : null);
        break;
      case 'File_Rename':
        if (typeof values.NewName === 'string') call('OnOfficeRenamed', values.NewName);
        break;
      case 'Doc_Title':
        if (typeof values.DocName !== 'string' || values.DocName === name) break;
        if (name !== undefined) call('OnOfficeRenamed', values.DocName);
        name = values.DocName;
        break;
      case 'UI_Close':
        call('OnOfficeClose');
        break;
    }
  };
  window.addEventListener('message', received);

  return {
    /** Save As under this name (the editor answers Action_Save_Resp, then continues with the new file). */
    saveAs: filename => post('Action_SaveAs', { Filename: filename, Notify: true }),
    dispose: () => window.removeEventListener('message', received),
  };
}

export default function init() {
  globalThis.storageOffice = Object.assign(globalThis.storageOffice ?? {}, { connect });
  return {
    dispose() {
      if (globalThis.storageOffice?.connect === connect) delete globalThis.storageOffice;
    },
  };
}
