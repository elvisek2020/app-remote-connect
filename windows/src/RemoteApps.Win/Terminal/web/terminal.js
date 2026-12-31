'use strict';

// Stránka terminálu. S aplikací mluví jen zprávami: ke stránce jde výstup jako text v base64 a povely jako
// { type, value }, zpátky jen { type, value }. Výstup serveru je nedůvěryhodný; o schránce, odkazech a vkládání
// rozhoduje aplikace (TerminalView.cs).
(() => {
    const host = window.chrome.webview;
    const container = document.getElementById('terminal');
    const linkTip = document.getElementById('link');

    const fontSizes = { smallest: 8, standard: 14, largest: 28 };
    const largestClipboardWrite = 1 << 20;
    const inputPiece = 1 << 20;

    const themes = {
        dark: {
            background: '#0c0c0c', foreground: '#e6e6e6', cursor: '#e6e6e6', cursorAccent: '#0c0c0c', selectionBackground: '#4a6a9a',
            // Výchozí odstíny jsou na černé skoro nečitelné.
            red: '#e5534b', blue: '#5b8def', brightBlack: '#80838a',
        },
        light: { background: '#ffffff', foreground: '#1f1f1f', cursor: '#1f1f1f', cursorAccent: '#ffffff', selectionBackground: '#add6ff' },
    };

    let terminal, fit;

    // Půlka znaku (rozříznutá emoji) by celou zprávu znehodnotila.
    const post = (type, value = null) => host.postMessage({ type, value: typeof value === 'string' ? value.toWellFormed() : value });

    /** Z rychle opakovaných hodnot pošle jen poslední, takže server aplikaci zprávami nezahltí. */
    function latest(type, delay) {
        let timer = 0, last;
        return value => {
            last = value;
            timer ||= setTimeout(() => { timer = 0; post(type, last); last = undefined; }, delay);
        };
    }

    const reportSize = latest('size', 50);
    const reportTitle = latest('title', 100);
    const reportBell = latest('bell', 200);
    const reportClipboardWrite = latest('copy', 100);

    // Bajty

    const decode = typeof Uint8Array.fromBase64 === 'function'
        ? text => Uint8Array.fromBase64(text)
        : text => Uint8Array.from(atob(text), character => character.charCodeAt(0));

    function encode(bytes) {
        let text = '';
        for (let start = 0; start < bytes.length; start += 8192) text += String.fromCharCode(...bytes.subarray(start, start + 8192));
        return btoa(text);
    }

    function sendInput(bytes) {
        for (let start = 0; start < bytes.length; start += inputPiece) post('input', encode(bytes.subarray(start, start + inputPiece)));
    }

    // Schránka

    function copySelection() {
        if (!terminal.hasSelection()) return false;
        post('copy', terminal.getSelection());
        // Příští Ctrl+C už má program přerušit.
        terminal.clearSelection();
        return true;
    }

    function paste(text, isConfirmed) {
        // xterm nechá v textu i Esc, kterým by se dalo z vložení v závorkách utéct a spustit příkaz.
        const safe = text.replace(/[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f]/g, '');
        if (!isConfirmed && !terminal.modes.bracketedPasteMode && /[\r\n]/.test(safe)) post('confirm-paste', safe);
        else if (safe) terminal.paste(safe);
    }

    /** OSC 52: program na serveru smí do schránky zapsat, ale číst z ní ne. */
    function clipboardFromServer(data) {
        const separator = data.indexOf(';');
        const target = data.slice(0, separator);
        if (separator < 0 || (target && !target.includes('c')) || data.length > largestClipboardWrite * 1.5) return true;
        try {
            const bytes = decode(data.slice(separator + 1));
            const text = new TextDecoder('utf-8', { fatal: true }).decode(bytes);
            if (text && bytes.length <= largestClipboardWrite) reportClipboardWrite(text);
        } catch { /* Neplatný obsah nebo dotaz „?“. */ }
        return true;
    }

    // Odkazy

    function webLink(text) {
        const url = URL.parse(text);
        return url && ['http:', 'https:'].includes(url.protocol) ? url.href : null;
    }

    const links = {
        activate(event, text) {
            const url = webLink(text);
            if (url && event.ctrlKey) post('link', url);
        },
        /** Text odkazu si volí server, proto je vidět, kam doopravdy vede. Počítač je vždycky celý a první; jméno před
         *  zavináčem ani dlouhá cesta ho nesmí odsunout z dohledu. */
        hover(event, text) {
            const url = webLink(text);
            if (!url) return;
            const { origin, pathname, search, hash } = new URL(url);
            const rest = pathname + search + hash;
            linkTip.textContent = `Ctrl+klepnutí otevře ${origin}${rest.length > 200 ? rest.slice(0, 200) + '…' : rest}`;
            linkTip.classList.toggle('top', event.clientY > innerHeight / 2);
            linkTip.hidden = false;
        },
        leave() { linkTip.hidden = true; },
    };

    // Písmo a velikost

    function setFontSize(size) {
        const next = Math.min(Math.max(Math.round(size), fontSizes.smallest), fontSizes.largest);
        if (next === terminal.options.fontSize) return false;
        terminal.options.fontSize = next;
        fit.fit();
        return true;
    }

    function changeFontSize(size) {
        if (setFontSize(size)) post('font-size', terminal.options.fontSize);
    }

    // Klávesnice

    /** Podržené Ctrl+C zkopíruje výběr jednou a dál nic; bez toho by opakování program přerušilo. */
    let isCopying = false;

    /** Vrací false pro klávesy, které do terminálu nepatří. AltGr hlásí Windows jako Ctrl+Alt, takže česká @ (AltGr+V)
     *  nesmí vypadat jako Ctrl+V. */
    function handleKey(event) {
        if (event.type !== 'keydown') return true;
        // Po samotném AltGr by xterm spolkl příští šipku.
        if (event.key === 'AltGraph') return false;
        const { keyCode, key, code, ctrlKey, altKey, shiftKey, repeat } = event;
        if (!repeat) isCopying = false;
        const action = () => {
            if (altKey) {
                if (ctrlKey && key === 'Home') return () => post('leave');
                if (!ctrlKey && key === 'F4') return () => post('close');
                return null;
            }
            if (shiftKey && !ctrlKey && key === 'Insert' || ctrlKey && keyCode === 86) return () => { if (!repeat) post('paste'); };
            if (!ctrlKey) return null;
            if (keyCode === 67 && (shiftKey || isCopying || terminal.hasSelection())) return () => { isCopying = copySelection() || isCopying; };
            if (key === '+' || key === '=' || code === 'NumpadAdd') return () => changeFontSize(terminal.options.fontSize + 1);
            if (key === '-' || code === 'NumpadSubtract') return () => changeFontSize(terminal.options.fontSize - 1);
            if (keyCode === 48 && !shiftKey || code === 'Numpad0') return () => changeFontSize(fontSizes.standard);
            return null;
        };
        const run = action();
        if (!run) return true;
        event.preventDefault();
        run();
        return false;
    }

    // Události prohlížeče, které by obešly aplikaci; zachytí se dřív než v xterm.

    function capture(type, handler) {
        window.addEventListener(type, event => {
            if (!terminal || handler(event) === false) return;
            event.preventDefault();
            event.stopImmediatePropagation();
        }, { capture: true, passive: false });
    }

    capture('paste', () => post('paste'));
    capture('copy', () => { copySelection(); });
    capture('cut', () => { copySelection(); });
    capture('dragover', () => {});
    capture('drop', () => {});
    capture('contextmenu', event => {
        // Když si myš bere program, patří mu i pravé tlačítko; se Shiftem se vkládá i tak.
        if (event.button === 2 && (event.shiftKey || terminal.modes.mouseTrackingMode === 'none')) post('paste');
    });

    let wheel = 0;
    capture('wheel', event => {
        if (!event.ctrlKey) return false;
        wheel += event.deltaMode === WheelEvent.DOM_DELTA_PIXEL ? event.deltaY : event.deltaY * 40;
        if (Math.abs(wheel) < 50) return;
        changeFontSize(terminal.options.fontSize - Math.sign(wheel));
        wheel = 0;
    });

    window.addEventListener('focus', () => terminal?.focus());

    // Šipka, kterou si xterm nevzal (po mrtvé klávese), by posunula kurzor ve skrytém poli a příští skládaný znak by
    // odešel špatně.
    window.addEventListener('keydown', event => { if (/^(Arrow|Home|End|Page)/.test(event.key)) event.preventDefault(); });

    // Start

    /** Vlastní styly by xterm vkládal způsobem, který zásady stránky (CSP) zakazují. */
    function allowTerminalStyles(nonce) {
        const createElement = Document.prototype.createElement;
        Document.prototype.createElement = function (name, options) {
            const element = createElement.call(this, name, options);
            if (name === 'style') element.nonce = nonce;
            return element;
        };
        const setAttribute = Element.prototype.setAttribute;
        Element.prototype.setAttribute = function (name, value) {
            if (name === 'style') this.style.cssText = value;
            else setAttribute.call(this, name, value);
        };
    }

    function setTheme(isDark) {
        document.body.classList.toggle('light', !isDark);
        terminal.options.theme = isDark ? themes.dark : themes.light;
        // Barvy programů počítají s tmavým pozadím, na světlém by žlutá a bílá zmizely.
        terminal.options.minimumContrastRatio = isDark ? 1 : 4.5;
    }

    function start({ nonce, isDark, fontSize, screenReader, notice }) {
        allowTerminalStyles(nonce);
        Terminal.strings.promptLabel = 'Vstup terminálu';
        Terminal.strings.tooMuchOutput = 'Výstupu je příliš na předčítání, projdi si ho po řádcích.';
        terminal = new Terminal({
            allowProposedApi: true,
            cursorBlink: true,
            fontFamily: '"Cascadia Mono", Consolas, "Courier New", monospace',
            fontSize: fontSizes.standard,
            linkHandler: links,
            logLevel: 'off',
            screenReaderMode: screenReader,
            scrollback: 5000,
        });
        fit = new FitAddon.FitAddon();
        terminal.loadAddon(fit);
        terminal.loadAddon(new Unicode11Addon.Unicode11Addon());
        terminal.unicode.activeVersion = '11';
        terminal.loadAddon(new WebLinksAddon.WebLinksAddon(links.activate, links));
        terminal.parser.registerOscHandler(52, clipboardFromServer);
        terminal.attachCustomKeyEventHandler(handleKey);

        const encoder = new TextEncoder();
        terminal.onData(text => sendInput(encoder.encode(text)));
        terminal.onBinary(text => sendInput(Uint8Array.from(text, character => character.charCodeAt(0))));
        terminal.onTitleChange(title => reportTitle(title.slice(0, 1000)));
        terminal.onBell(() => reportBell(null));

        terminal.open(container);
        setTheme(isDark);
        setFontSize(fontSize);
        fit.fit();
        terminal.onResize(({ cols, rows }) => reportSize([cols, rows]));
        new ResizeObserver(() => fit.fit()).observe(container);
        if (notice) terminal.write(notice);
        // Povel k převzetí klávesnice mohl přijít dřív, než tu terminál byl.
        if (document.hasFocus()) terminal.focus();
        post('size', [terminal.cols, terminal.rows]);
    }

    const commands = {
        paste: ({ text, isConfirmed }) => paste(text, isConfirmed),
        focus: () => terminal.focus(),
        theme: isDark => setTheme(isDark),
        'font-size': size => setFontSize(size),
        'screen-reader': isOn => { terminal.options.screenReaderMode = isOn; },
        clear: () => { terminal.clear(); terminal.clearSelection(); },
    };

    host.addEventListener('message', ({ data }) => {
        if (typeof data === 'string') {
            const bytes = decode(data);
            terminal.write(bytes, () => post('consumed', bytes.length));
        } else if (data.type === 'start' && !terminal) {
            start(data.value);
        } else if (terminal && Object.hasOwn(commands, data.type)) {
            commands[data.type](data.value);
        }
    });

    post('ready');
})();
