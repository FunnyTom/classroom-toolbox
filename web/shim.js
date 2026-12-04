(function () {
  "use strict";
  if (window.picker) return;

  var wv = window.chrome && window.chrome.webview;
  var L = { pick: [], multi: [], list: [], reset: [], settings: [] };
  // 等待中的 Promise 用队列而不是单个 resolve：
  // 单槽时若连续发两次请求，前一个 Promise 会被覆盖、永远不 resolve，调用方就永远卡在 await 上。
  var W = { init: [], export: [], annoRoot: [], annoOpen: [] };
  var initMsg = null;            // init 结果缓存：重复 loadState 直接拿
  var readySent = false;         // ready 只发一次，免得宿主回两遍 init

  function post(o) { if (wv) { try { wv.postMessage(o); } catch (e) {} } }

  window.picker = {
    loadState: function () {
      return new Promise(function (res) {
        if (initMsg) { res(initMsg); return; }
        W.init.push(res);
        if (!readySent) { readySent = true; post({ cmd: "ready" }); }
      });
    },
    saveState: function (patch) { post({ cmd: "saveState", patch: patch || {} }); },
    setMode: function (big) { post({ cmd: "setMode", big: !!big }); },
    // 小窗模式：把窗口高度改成界面量出来的内容高度（DIP）
    fitStd: function (h) { post({ cmd: "fitStd", h: Math.round(h || 0) }); },
    setPin: function (on) { post({ cmd: "setPin", on: !!on }); },
    // 把页面真实的 devicePixelRatio 报给宿主：宿主用它增量抵消系统缩放
    dpr: function (v) { post({ cmd: "dpr", v: Number(v) || 1 }); },
    // 界面大小：0 = 自动（按屏幕推算），其它值 = 手动档位（1.15 等）
    setUIScale: function (v) { post({ cmd: "setUIScale", v: Number(v) || 0 }); },
    setAutoStart: function (on) { post({ cmd: "setAutoStart", on: !!on }); },
    setFullscreen: function (on) { post({ cmd: "setFullscreen", on: !!on }); },
    collapse: function () { post({ cmd: "collapse" }); },
    quit: function () { post({ cmd: "quit" }); },
    timerDone: function () { post({ cmd: "timerDone" }); },
    dragStart: function (pt) { post({ cmd: "dragStart", pt: pt || "" }); },
    dragMove: function (x, y, pt) { post({ cmd: "dragMove", x: x, y: y, pt: pt || "" }); },
    resizeStart: function (pt, edge) { post({ cmd: "resizeStart", pt: pt || "", edge: edge }); },
    dragEnd: function () { post({ cmd: "dragEnd" }); },
    calibratePalm: function () { post({ cmd: "calibratePalm" }); },
    reset: function () { post({ cmd: "reset" }); },
    saveTemplate: function () { post({ cmd: "saveTemplate" }); },
    // 进入截屏批注：抓屏与全屏窗都在宿主侧，页面只负责发请求
    startAnnotate: function () { post({ cmd: "annotate" }); },
    // 批注面板（就是本窗口）按 Esc / 点"收起"时请宿主把它收回批注窗之下
    closeAnnotatePanel: function () { post({ cmd: "closeAnnotatePanel" }); },

    // 界面脚本跑到尾部的回执：宿主据此判断"界面真的能用"而不只是"文档加载了"
    uiReady: function (info) { post({ cmd: "uiReady", info: info || {} }); },

    // 诊断日志：写一行；导出纯文本 .log 由宿主拼装并弹另存为
    log: function (rec) { post({ cmd: "log", line: JSON.stringify(rec || {}) }); },
    jsError: function (info) {
      info = info || {};
      post({
        cmd: "jsError",
        msg: String(info.msg || ""),
        src: String(info.src || ""),
        line: Number(info.line) || 0,
        col: Number(info.col) || 0,
        stack: String(info.stack || "")
      });
    },
    exportDiag: function () {
      return new Promise(function (res) {
        W.export.push(res);
        post({ cmd: "exportDiag" });
      });
    },
    // 课堂批注储存位置：弹系统文件夹选择框（只改设置，不搬文件）
    chooseAnnotateRoot: function () {
      return new Promise(function (res) {
        W.annoRoot.push(res);
        post({ cmd: "chooseAnnotateRoot" });
      });
    },
    openAnnotateRoot: function () {
      return new Promise(function (res) {
        W.annoOpen.push(res);
        post({ cmd: "openAnnotateRoot" });
      });
    },

    onPick: function (cb) { L.pick.push(cb); },
    onMulti: function (cb) { L.multi.push(cb); },
    onList: function (cb) { L.list.push(cb); },
    onReset: function (cb) { L.reset.push(cb); },
    onSettings: function (cb) { L.settings.push(cb); }
  };

  function fire(k, a) {
    for (var i = 0; i < L[k].length; i++) { try { L[k][i](a); } catch (e) {} }
  }

  window.__host = function (msg) {
    if (!msg || !msg.type) return;
    if (msg.type === "init") {
      initMsg = msg;
      var q = W.init; W.init = [];
      for (var i = 0; i < q.length; i++) { try { q[i](msg); } catch (e) {} }
      return;
    }
    if (msg.type === "autoStartResult") {
      if (window.__onAutoStartResult) window.__onAutoStartResult(!!msg.ok);
      return;
    }
    if (msg.type === "templateResult") {
      if (window.__onTemplateResult) window.__onTemplateResult(!!msg.ok, msg.msg || "", msg.path || "");
      return;
    }
    if (msg.type === "exportResult") {
      var eq = W.export.shift();
      if (eq) eq(msg);
      return;
    }
    if (msg.type === "annotateRootResult") {
      var aq = W.annoRoot.shift();
      if (aq) aq(msg);
      return;
    }
    if (msg.type === "annotateRootOpenResult") {
      var oq = W.annoOpen.shift();
      if (oq) oq(msg);
      return;
    }
    if (msg.type === "sync") {
      if (window.__hostOnSync) window.__hostOnSync(msg.state);
      return;
    }
    if (msg.type === "roster") {
      if (window.__hostOnRoster) window.__hostOnRoster(msg);
      return;
    }
    if (msg.type === "rosterSaved") {
      if (window.__hostOnRosterSaved) window.__hostOnRosterSaved(msg);
      return;
    }
    if (msg.type === "anonFreeze") {
      try { if (window.__anonFreeze) window.__anonFreeze(); } catch (e) {}
      return;
    }
    if (msg.type === "anonResume") {
      try { if (window.__anonResume) window.__anonResume(); } catch (e) {}
      return;
    }
    // 批注状态：批注按钮变色，再点「批注」只提示"已经进入批注模式了"
    if (msg.type === "annotateState") {
      try { if (window.__onAnnotateState) window.__onAnnotateState(!!msg.on); } catch (e) {}
      return;
    }
    // 批注中的点名面板（本窗口被顶到批注窗之上）开/关
    if (msg.type === "annotatePanel") {
      try { if (window.__onAnnotatePanel) window.__onAnnotatePanel(!!msg.on); } catch (e) {}
      return;
    }
    // 宿主让页面弹一句提示
    if (msg.type === "toast") {
      try { if (window.__toast) window.__toast(String(msg.msg || "")); } catch (e) {}
      return;
    }
    // 首帧探针：立刻在下一帧回话，宿主据此记下"展开到首帧"的延迟
    if (msg.type === "probe") {
      try { if (window.__probe) window.__probe(msg.t || 0); } catch (e) {}
      return;
    }
    if (msg.type === "fullscreen") {
      if (window.__onFullscreen) window.__onFullscreen(msg.n === 1);
      return;
    }
    var arg = { n: msg.n || 1, src: msg.src || "" };
    if (msg.type === "pick") fire("pick", arg);
    else if (msg.type === "multi") fire("multi", arg);
    else if (msg.type === "list") fire("list", arg);
    else if (msg.type === "reset") fire("reset", arg);
    else if (msg.type === "settings") fire("settings", arg);
  };
})();
