// 纯 Node 内置测试，直接加载生产脚本 ShimmerChat/wwwroot/js/util.js：
//   node --test ShimmerChat.Tests/Js/configPageShortcuts.test.mjs
// 配置页 Ctrl/Cmd+S 的回归守卫：默认 @bind 的输入控件只在 change（失焦）时提交，
// 快捷键必须先提交焦点控件里的待定编辑，再调用 .NET 保存。
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, resolve } from 'node:path';
import vm from 'node:vm';

const here = dirname(fileURLToPath(import.meta.url));
const utilSource = readFileSync(resolve(here, '../../ShimmerChat/wwwroot/js/util.js'), 'utf8');

function createHarness({ activeElement = null, modalOpen = false } = {}) {
    const documentListeners = new Map();
    const timers = new Map();
    let nextTimerId = 1;

    const document = {
        activeElement,
        addEventListener(type, handler) {
            const list = documentListeners.get(type) ?? [];
            list.push(handler);
            documentListeners.set(type, list);
        },
        removeEventListener(type, handler) {
            const list = documentListeners.get(type) ?? [];
            documentListeners.set(type, list.filter(item => item !== handler));
        },
        querySelector(selector) {
            if (selector === '.su-modal-mask') return modalOpen ? {} : null;
            return null;
        },
    };

    const windowObject = {
        addEventListener() { },
        removeEventListener() { },
        setTimeout(callback) {
            const id = nextTimerId++;
            timers.set(id, callback);
            return id;
        },
        clearTimeout(id) {
            timers.delete(id);
        },
    };

    const sandbox = {
        window: windowObject,
        document,
        console,
        setTimeout: windowObject.setTimeout,
        clearTimeout: windowObject.clearTimeout,
    };
    vm.runInNewContext(utilSource, sandbox, { filename: 'util.js' });

    return {
        document,
        shortcuts: windowObject.configPageShortcuts,
        pendingTimerCount: () => timers.size,
        documentListenerCount: type => (documentListeners.get(type) ?? []).length,
        runPendingTimers() {
            const callbacks = [...timers.values()];
            timers.clear();
            for (const callback of callbacks) callback();
        },
    };
}

function createDotNetRef(saved, log) {
    return {
        invokeMethodAsync(method) {
            log.push(`dotnet:${method}`);
            saved.push(method);
            return Promise.resolve();
        },
    };
}

function createSaveKeyEvent(overrides = {}) {
    return {
        key: 's',
        ctrlKey: true,
        metaKey: false,
        altKey: false,
        defaultPrevented: false,
        preventDefault() { this.defaultPrevented = true; },
        ...overrides,
    };
}

test('Ctrl+S 在文本输入框聚焦时先提交失焦 change，再执行保存', () => {
    const model = { name: '旧名称' };
    const log = [];
    const saved = [];
    let blurCount = 0;

    const harness = createHarness();
    const input = {
        tagName: 'INPUT',
        isContentEditable: false,
        value: '旧名称',
        // 浏览器在 blur 时同步派发 change，Blazor 的 @bind 此时才把值写回服务端模型。
        blur() {
            blurCount++;
            log.push('blur');
            harness.document.activeElement = harness.document.body;
            if (input.value !== model.name) {
                model.name = input.value;
                log.push('change');
            }
        },
    };
    harness.document.activeElement = input;
    harness.document.body = { tagName: 'BODY', isContentEditable: false };

    harness.shortcuts.register(createDotNetRef(saved, log));

    // 用户输入但尚未失焦：DOM 有值，服务端模型仍是旧值。
    input.value = '新名称';
    const event = createSaveKeyEvent();
    harness.shortcuts.handler(event);

    assert.equal(event.defaultPrevented, true, '必须阻止浏览器内置的保存网页');
    assert.equal(blurCount, 1, '必须先让焦点输入框失焦');
    assert.deepEqual(model, { name: '新名称' }, 'change 应已把新值写回模型');

    // 修复前：invokeMethodAsync 会同步发生在 change 之前，服务端保存旧名称。
    assert.deepEqual(log, ['blur', 'change'], '保存调用必须等 change 提交之后');
    assert.equal(saved.length, 0, '保存不能在失焦事件同一时刻同步触发');

    harness.runPendingTimers();
    assert.deepEqual(log, ['blur', 'change', 'dotnet:SaveFromShortcut']);
    assert.deepEqual(saved, ['SaveFromShortcut']);
    assert.deepEqual(model, { name: '新名称' }, '保存执行时模型必须是新值');
});

test('焦点不在可编辑控件时仍可通过 Ctrl+S 保存且不会调用 blur', () => {
    const log = [];
    const saved = [];
    const body = { tagName: 'BODY', isContentEditable: false };
    const harness = createHarness({ activeElement: body });
    harness.shortcuts.register(createDotNetRef(saved, log));

    const event = createSaveKeyEvent({ key: 'S', metaKey: true, ctrlKey: false });
    harness.shortcuts.handler(event);

    assert.equal(event.defaultPrevented, true);
    assert.equal(typeof body.blur, 'undefined');
    assert.equal(harness.pendingTimerCount(), 1);
    harness.runPendingTimers();
    assert.deepEqual(saved, ['SaveFromShortcut']);
});

test('弹窗打开时不拦截也不保存', () => {
    const saved = [];
    let blurCount = 0;
    const input = {
        tagName: 'INPUT',
        isContentEditable: false,
        blur() { blurCount++; },
    };
    const harness = createHarness({ activeElement: input, modalOpen: true });
    harness.shortcuts.register(createDotNetRef(saved, []));

    const event = createSaveKeyEvent();
    harness.shortcuts.handler(event);

    assert.equal(event.defaultPrevented, false);
    assert.equal(blurCount, 0);
    assert.equal(harness.pendingTimerCount(), 0);
    assert.deepEqual(saved, []);
});

test('注销或重新注册会取消尚未触发的保存并移除监听', () => {
    const log = [];
    const saved = [];
    const oldRef = createDotNetRef(saved, log);
    const harness = createHarness({ activeElement: { tagName: 'BODY', isContentEditable: false } });
    harness.shortcuts.register(oldRef);

    harness.shortcuts.handler(createSaveKeyEvent());
    assert.equal(harness.pendingTimerCount(), 1);

    harness.shortcuts.unregister();
    assert.equal(harness.pendingTimerCount(), 0, '页面销毁后不应再发起保存');
    assert.equal(harness.documentListenerCount('keydown'), 0);
    harness.runPendingTimers();
    assert.deepEqual(saved, []);

    // 重新注册后由新页面接管：上一个页面的引用不能继续收到保存调用。
    const newLog = [];
    const newSaved = [];
    harness.shortcuts.register(createDotNetRef(newSaved, newLog));
    harness.shortcuts.handler(createSaveKeyEvent());
    harness.runPendingTimers();
    assert.deepEqual(newSaved, ['SaveFromShortcut']);
    assert.deepEqual(saved, []);
    harness.shortcuts.unregister();
});

test('连续按 Ctrl+S 只安排一次保存', () => {
    const log = [];
    const saved = [];
    const harness = createHarness({ activeElement: { tagName: 'BODY', isContentEditable: false } });
    harness.shortcuts.register(createDotNetRef(saved, log));

    harness.shortcuts.handler(createSaveKeyEvent());
    harness.shortcuts.handler(createSaveKeyEvent({ key: 'S' }));

    assert.equal(harness.pendingTimerCount(), 1);
    harness.runPendingTimers();
    assert.deepEqual(saved, ['SaveFromShortcut']);
    harness.shortcuts.unregister();
});
