// 中央内容区宽度拖拽。
//
// 拖拽期间由这里直接修改页面根元素的 --chat-content-width，使消息区与输入区
// 在同一帧内同步伸缩；只在落点回调 .NET 一次，避免每个 pointermove 都跨 SignalR。
// 双击复位与键盘微调由 Blazor 事件处理，避免同一按键被两套监听重复执行。
window.chatContentResize = (function () {
    'use strict';

    var registrations = new WeakMap();

    function clampWidth(value, min, max) {
        return Math.min(max, Math.max(min, Math.round(value)));
    }

    function parseOptions(raw) {
        if (!raw) {
            console.error('chatContentResize: resize options are required.');
            return null;
        }

        var min = Number(raw.min);
        var max = Number(raw.max);
        var defaultWidth = Number(raw.defaultWidth);
        if (!Number.isFinite(min) || !Number.isFinite(max) || !Number.isFinite(defaultWidth)
            || min <= 0 || max < min || defaultWidth < min || defaultWidth > max) {
            console.error('chatContentResize: invalid resize options.', raw);
            return null;
        }

        return { min: Math.round(min), max: Math.round(max), defaultWidth: Math.round(defaultWidth) };
    }

    // 对称调整：手柄离页面中线越远内容越宽，左、右任一柄得到相同宽度。
    function widthFromPointer(side, startWidth, startX, clientX) {
        var delta = side === 'left' ? startX - clientX : clientX - startX;
        return startWidth + delta * 2;
    }

    function readConfiguredWidth(page, options) {
        var raw = window.getComputedStyle(page).getPropertyValue('--chat-content-width').trim();
        var value = parseFloat(raw);
        if (!Number.isFinite(value)) {
            console.error('chatContentResize: page is missing a numeric --chat-content-width.', raw);
            return options.defaultWidth;
        }

        return clampWidth(value, options.min, options.max);
    }

    function detach(page) {
        var state = registrations.get(page);
        if (!state) return false;

        if (state.active) state.cancel();
        state.handles.forEach(function (handle) {
            handle.removeEventListener('pointerdown', state.onPointerDown);
            handle.removeEventListener('pointermove', state.onPointerMove);
            handle.removeEventListener('pointerup', state.onPointerUp);
            handle.removeEventListener('pointercancel', state.onPointerCancel);
            handle.removeEventListener('lostpointercapture', state.onLostPointerCapture);
        });
        registrations.delete(page);
        return true;
    }

    function attach(page, leftHandle, rightHandle, dotNetRef, rawOptions) {
        if (!page || !leftHandle || !rightHandle || !dotNetRef) {
            console.error('chatContentResize: page, both handles and the .NET callback reference are required.');
            return false;
        }

        var options = parseOptions(rawOptions);
        if (!options) return false;

        // 同一页面重复挂载时先清理旧监听，防止指针事件被处理两次。
        detach(page);

        var handles = [leftHandle, rightHandle];
        if (leftHandle.getAttribute('data-chat-resize') !== 'left'
            || rightHandle.getAttribute('data-chat-resize') !== 'right') {
            console.error('chatContentResize: handles are missing their resize side markers.');
            return false;
        }

        var state = {
            handles: handles,
            active: null,
            onPointerDown: null,
            onPointerMove: null,
            onPointerUp: null,
            onPointerCancel: null,
            onLostPointerCapture: null,
            cancel: null
        };

        function syncAria(width) {
            handles.forEach(function (handle) {
                handle.setAttribute('aria-valuenow', String(width));
            });
        }

        function applyWidth(width) {
            page.style.setProperty('--chat-content-width', width + 'px');
            syncAria(width);
        }

        function notify(width) {
            try {
                var promise = dotNetRef.invokeMethodAsync('OnContentResizeCommitted', width);
                if (promise && typeof promise.catch === 'function') {
                    promise.catch(function (error) {
                        console.error('chatContentResize: failed to notify .NET of the new width.', error);
                    });
                }
            } catch (error) {
                console.error('chatContentResize: failed to invoke .NET width callback.', error);
            }
        }

        function finish(commit) {
            var active = state.active;
            if (!active) return;

            state.active = null;
            page.classList.remove('chat-content-resizing');
            active.handle.classList.remove('is-dragging');
            delete active.handle.dataset.width;

            if (typeof active.handle.hasPointerCapture === 'function'
                && active.handle.hasPointerCapture(active.pointerId)) {
                try {
                    active.handle.releasePointerCapture(active.pointerId);
                } catch (error) {
                    console.error('chatContentResize: failed to release pointer capture.', error);
                }
            }

            if (commit) {
                applyWidth(active.width);
                notify(active.width);
            } else {
                // 点击（没有移动）或 pointercancel：恢复拖动前的持久化宽度，不改偏好。
                applyWidth(active.configuredWidth);
            }
        }

        state.cancel = function () { finish(false); };

        state.onPointerDown = function (event) {
            if (state.active) return;
            if (event.pointerType === 'mouse' && event.button !== 0) return;

            var handle = event.currentTarget;
            var side = handle.getAttribute('data-chat-resize');
            var configuredWidth = readConfiguredWidth(page, options);
            // 已保存宽度可能大于当前窗口：从实际可见宽度起步，向内拖动立即生效；
            // 物理拖拽也不能超过当前窗口宽度，避免“拖到头但画面不动”。
            var availableWidth = Math.max(page.clientWidth, options.min);
            var dragMax = Math.min(options.max, availableWidth);
            var startWidth = clampWidth(Math.min(configuredWidth, availableWidth), options.min, dragMax);

            if (typeof handle.setPointerCapture === 'function') {
                try {
                    handle.setPointerCapture(event.pointerId);
                } catch (error) {
                    console.error('chatContentResize: failed to capture the pointer.', error);
                }
            }

            state.active = {
                pointerId: event.pointerId,
                handle: handle,
                side: side,
                startX: event.clientX,
                configuredWidth: configuredWidth,
                maxWidth: dragMax,
                startWidth: startWidth,
                width: startWidth,
                moved: false
            };
            page.classList.add('chat-content-resizing');
            handle.classList.add('is-dragging');
            handle.dataset.width = startWidth + ' px';
        };

        state.onPointerMove = function (event) {
            var active = state.active;
            if (!active || event.pointerId !== active.pointerId) return;

            var width = clampWidth(
                widthFromPointer(active.side, active.startWidth, active.startX, event.clientX),
                options.min,
                active.maxWidth);
            if (width === active.width && event.clientX === active.startX) return;
            active.moved = true;
            active.width = width;
            active.handle.dataset.width = width + ' px';
            applyWidth(width);
        };

        state.onPointerUp = function (event) {
            if (!state.active || event.pointerId !== state.active.pointerId) return;
            finish(state.active.moved && state.active.width !== state.active.startWidth);
        };

        state.onPointerCancel = function (event) {
            if (!state.active || event.pointerId !== state.active.pointerId) return;
            finish(false);
        };

        state.onLostPointerCapture = function (event) {
            if (!state.active || event.pointerId !== state.active.pointerId) return;
            finish(false);
        };

        handles.forEach(function (handle) {
            handle.addEventListener('pointerdown', state.onPointerDown);
            handle.addEventListener('pointermove', state.onPointerMove);
            handle.addEventListener('pointerup', state.onPointerUp);
            handle.addEventListener('pointercancel', state.onPointerCancel);
            handle.addEventListener('lostpointercapture', state.onLostPointerCapture);
        });
        registrations.set(page, state);
        return true;
    }

    function isAttached(page) {
        return registrations.has(page);
    }

    return {
        attach: attach,
        detach: detach,
        isAttached: isAttached,
        widthFromPointer: widthFromPointer,
        clampWidth: clampWidth
    };
})();
