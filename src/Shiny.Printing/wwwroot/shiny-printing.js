// Shiny.Printing.Blazor - drives the browser print dialog for PDF / image / HTML content.
// Each helper loads the content into a hidden iframe and calls print() on it. The frame's document
// must be same-origin with the page: print() is not reachable on a cross-origin WindowProxy, so a
// data: URL (an opaque origin) or another site's page can never be printed this way. Content is
// therefore loaded from a blob: URL (which takes the page's origin) or srcdoc, and a failure rejects
// the promise so .NET reports it instead of a print that never happened.

function printFrame(load) {
    return new Promise((resolve, reject) => {
        const iframe = document.createElement("iframe");
        iframe.style.position = "fixed";
        iframe.style.right = "0";
        iframe.style.bottom = "0";
        iframe.style.width = "0";
        iframe.style.height = "0";
        iframe.style.border = "0";

        let settled = false;
        let release = null;
        const finish = (error) => {
            if (settled) return;
            settled = true;

            // Give the print dialog time to grab the frame before we remove it.
            setTimeout(() => {
                iframe.remove();
                if (release) release();
            }, 1000);

            if (error) reject(error);
            else resolve();
        };

        // Inserted before onload is attached: Chromium and WebKit fire the initial about:blank load
        // synchronously on insertion, which would otherwise print an empty frame before the content
        // is even loaded (and then print a second time once it is).
        document.body.appendChild(iframe);

        iframe.onload = () => {
            try {
                const win = iframe.contentWindow;
                win.focus();
                win.print();
                finish();
            } catch (e) {
                finish(e);
            }
        };

        try {
            release = load(iframe) || null;
        } catch (e) {
            finish(e);
        }
    });
}

function dataUrl(base64, mime) {
    return `data:${mime};base64,${base64}`;
}

function blobUrl(base64, mime) {
    const bytes = Uint8Array.from(atob(base64), c => c.charCodeAt(0));
    return URL.createObjectURL(new Blob([bytes], { type: mime }));
}

export function printPdf(base64) {
    return printFrame((iframe) => {
        const url = blobUrl(base64, "application/pdf");
        iframe.src = url;
        return () => URL.revokeObjectURL(url);
    });
}

export function printImage(base64, mime) {
    return printFrame((iframe) => {
        // an image inside a srcdoc document - srcdoc inherits the page's origin, and the frame's load
        // event waits for the image
        iframe.srcdoc = `<html><head><style>@page{margin:0}body{margin:0}img{width:100%}</style></head><body><img src="${dataUrl(base64, mime)}"></body></html>`;
    });
}

export function printHtml(html) {
    return printFrame((iframe) => {
        iframe.srcdoc = html;
    });
}

export function printUrl(url) {
    const target = new URL(url, document.baseURI);
    if (target.origin !== location.origin) {
        return Promise.reject(new Error(`The browser cannot print a page from another origin (${target.origin}); fetch it and print it as HTML or a PDF instead.`));
    }

    return printFrame((iframe) => {
        iframe.src = target.href;
    });
}
