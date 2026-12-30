export async function downloadFileFromStream(fileName, contentStreamReference) {
    const arrayBuffer = await contentStreamReference.arrayBuffer();
    const blob = new Blob([arrayBuffer], { type: "application/pdf" });
    const objectUrl = URL.createObjectURL(blob);
    const anchor = document.createElement("a");

    try {
        anchor.href = objectUrl;
        anchor.download = fileName;
        anchor.rel = "noopener";
        document.body.appendChild(anchor);
        anchor.click();
    } finally {
        anchor.remove();
        // Give the browser a chance to start the download, then always release the URL.
        window.setTimeout(() => URL.revokeObjectURL(objectUrl), 1000);
    }
}
