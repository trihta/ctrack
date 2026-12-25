import { useQueryClient } from "@tanstack/react-query";
import { useCallback, useEffect, useRef, useState } from "react";
import { useNavigate } from "react-router";
import { findBill, findBillIn, type Bill } from "../bill";
import { Icon } from "../icons";
import { cut, findPaper, LOOK, moved, sharpness, type Quad } from "../paper";
import { sendReceipt } from "../scans";
import { ErrorText, FileButton } from "../ui";
import { t } from "../t";

const LOOK_EVERY = 160; // ms between looks at the picture
const STILL_FOR = 900; // ms the sheet must lie still before the photo is taken by itself
const BILL_EVERY = 700; // ms between looks for a payment slip's QR code

type Camera = "starting" | "on" | "refused" | "missing";
interface Shot { file: File; url: string; found: boolean }

/** The camera inside the app: outlines the receipt, takes the photo when it lies still, and cuts it out. */
export function Scan() {
  const go = useNavigate();
  const qc = useQueryClient();
  const video = useRef<HTMLVideoElement>(null);
  const stream = useRef<MediaStream | null>(null);
  const taking = useRef(false);
  const [camera, setCamera] = useState<Camera>("starting");
  const [quad, setQuad] = useState<Quad | null>(null);
  const [size, setSize] = useState({ width: 3, height: 4 });
  const [still, setStill] = useState(false);
  const [auto, setAuto] = useState(true);
  const [light, setLight] = useState<boolean | null>(null); // null: this camera has no light
  const [shot, setShot] = useState<Shot | null>(null);
  const [sent, setSent] = useState(0);
  const [sending, setSending] = useState(false);
  const [error, setError] = useState<unknown>(null);

  const stop = useCallback(() => { stream.current?.getTracks().forEach((t) => t.stop()); stream.current = null; }, []);
  const showBill = useCallback((bill: Bill) => { stop(); go("/planned", { state: { bills: [bill] }, replace: true }); }, [go, stop]);

  const start = useCallback(async () => {
    if (!navigator.mediaDevices?.getUserMedia) return setCamera("missing");
    setCamera("starting");
    try {
      const s = await navigator.mediaDevices.getUserMedia({ audio: false, video: { facingMode: { ideal: "environment" }, width: { ideal: 2560 }, height: { ideal: 1920 } } });
      if (!video.current) return s.getTracks().forEach((t) => t.stop()); // left in the meantime
      stream.current = s;
      video.current.srcObject = s;
      await video.current.play();
      const can = s.getVideoTracks()[0].getCapabilities?.() as (MediaTrackCapabilities & { torch?: boolean }) | undefined;
      setLight(can?.torch ? false : null);
      setCamera("on");
    } catch (e) {
      const name = e instanceof DOMException ? e.name : "";
      if (name !== "AbortError") setCamera(name === "NotAllowedError" || name === "SecurityError" ? "refused" : "missing");
    }
  }, []);

  useEffect(() => { void start(); return stop; }, [start, stop]);

  // The camera is off while the app is in the background, and comes back with it.
  useEffect(() => {
    const change = () => { if (document.hidden) stop(); else if (!stream.current) void start(); };
    document.addEventListener("visibilitychange", change);
    return () => document.removeEventListener("visibilitychange", change);
  }, [start, stop]);

  const take = useCallback(async () => {
    const v = video.current;
    const track = stream.current?.getVideoTracks()[0];
    if (!v || !track || taking.current) return;
    taking.current = true;
    setError(null);
    try {
      const photo = await fullPicture(v, track);
      const found = findPaper(small(photo, photo.width, photo.height));
      const part = cut(found, photo.width, photo.height);
      const canvas = document.createElement("canvas");
      canvas.width = part.width; canvas.height = part.height;
      canvas.getContext("2d")!.drawImage(photo, part.x, part.y, part.width, part.height, 0, 0, part.width, part.height);
      photo.close();
      const blob = await new Promise<Blob | null>((done) => canvas.toBlob(done, "image/jpeg", 0.92));
      if (!blob) throw new Error(t("The photo could not be taken. Try again."));
      setShot({ file: new File([blob], "scan.jpg", { type: "image/jpeg" }), url: URL.createObjectURL(blob), found: !!found });
      navigator.vibrate?.(40);
    } catch (e) {
      setError(e);
    } finally {
      taking.current = false;
    }
  }, []);

  // Looks at the picture a few times a second while the camera is on and no photo is being shown.
  const looking = camera === "on" && !shot;
  useEffect(() => {
    if (!looking) return;
    let last: Quad | null = null, since = 0, billAt = 0, busy = false, over = false, best = 0;
    const timer = window.setInterval(() => {
      const v = video.current;
      if (!v?.videoWidth || taking.current) return;
      const now = performance.now();
      const picture = small(v, v.videoWidth, v.videoHeight);
      const q = findPaper(picture);
      setSize({ width: v.videoWidth, height: v.videoHeight });
      setQuad(q);
      if (!q || !last || moved(q, last) > 0.02) { since = now; best = 0; }
      last = q;
      const sharp = sharpness(picture);
      best = Math.max(best, sharp);
      const calm = !!q && now - since > STILL_FOR / 3;
      setStill(calm);
      // By itself only when it lies still, and not in a moment when the camera is refocusing.
      if (auto && q && now - since > STILL_FOR && sharp > 0.8 * best) { since = now; void take(); }
      if (!busy && now - billAt > BILL_EVERY) {
        busy = true;
        billAt = now;
        void findBillIn(frame(v)).then((bill) => { if (bill && !over) showBill(bill); }).finally(() => { busy = false; });
      }
    }, LOOK_EVERY);
    return () => { over = true; window.clearInterval(timer); };
  }, [looking, auto, take, showBill]);

  const again = () => { if (shot) URL.revokeObjectURL(shot.url); setShot(null); setQuad(null); setError(null); };
  useEffect(() => () => { if (shot) URL.revokeObjectURL(shot.url); }, [shot]);

  const send = async (file: File, more: boolean) => {
    setSending(true);
    setError(null);
    try {
      const bill = await findBill(file);
      if (bill) return showBill(bill);
      const { id } = await sendReceipt(file);
      await qc.invalidateQueries({ queryKey: ["scans"] });
      if (!more) { stop(); go(sent ? "/receipts" : `/receipts?scan=${id}`, { replace: true }); return; }
      setSent(sent + 1);
      again();
    } catch (e) {
      setError(e);
    } finally {
      setSending(false);
    }
  };

  const toggleLight = async () => {
    const track = stream.current?.getVideoTracks()[0];
    try {
      await track?.applyConstraints({ advanced: [{ torch: !light } as MediaTrackConstraintSet] });
      setLight(!light);
    } catch { setLight(null); }
  };

  const close = () => { stop(); if (window.history.state?.idx > 0) go(-1); else go("/receipts", { replace: true }); };
  const off = camera === "refused" || camera === "missing";

  return (
    <main className="scan" aria-label={t("Scan")}>
      <header>
        <button type="button" className="icon" aria-label={t("Close")} onClick={close}><Icon name="close" size={24} /></button>
        <span role="status">{sent > 0 && !shot ? t("{0} sent", sent) : ""}</span>
        {light !== null && !shot ? <button type="button" className="icon" aria-pressed={light} aria-label={t("Light")} onClick={toggleLight}><Icon name="light" size={24} /></button> : <span className="icon" />}
      </header>
      <div className="view">
        <div className="picture" hidden={!!shot || off}>
          <video ref={video} playsInline muted />
          {quad && <svg viewBox={`0 0 ${size.width} ${size.height}`} aria-hidden="true"><polygon className={still ? "still" : undefined} points={quad.map((p) => `${p.x * size.width},${p.y * size.height}`).join(" ")} /></svg>}
        </div>
        {shot && <img src={shot.url} alt={t("The photo")} />}
        {off && (
          <div className="off">
            <p>{camera === "refused" ? t("{app} does not have permission to use the camera. Allow access in the browser settings for this site, or take the photo with the camera app.") : t("No camera was detected. Select a photo or a PDF instead.")}</p>
            <FileButton label={t("Use the camera app")} camera primary disabled={sending} onFiles={([f]) => f && void send(f, false)} />
            <FileButton label={t("Select a file")} disabled={sending} onFiles={([f]) => f && void send(f, false)} />
          </div>
        )}
      </div>
      <footer>
        <ErrorText error={error} />
        {shot ? (
          <>
            <p>{shot.found ? t("Make sure that the photo shows the complete receipt and is legible.") : t("The edges of the receipt were not detected. The full image is used.")}</p>
            <div className="row">
              <button type="button" disabled={sending} onClick={again}>{t("Retake")}</button>
              <button type="button" disabled={sending} onClick={() => void send(shot.file, true)}>{t("Send and scan next")}</button>
              <button type="button" className="primary" disabled={sending} onClick={() => void send(shot.file, false)}>{sending ? t("Sending…") : t("Send")}</button>
            </div>
          </>
        ) : !off && (
          <>
            <p>{camera === "starting" ? t("Starting the camera…") : quad ? (still ? t("Hold the phone steady…") : t("Hold the phone above the receipt.")) : t("Place the receipt flat on a darker surface. Payment slips are recognised by their QR code.")}</p>
            <div className="row">
              <label className="check"><input type="checkbox" checked={auto} onChange={(e) => setAuto(e.target.checked)} />{t("Automatic")}</label>
              <button type="button" className="shutter" aria-label={t("Take photo")} disabled={camera !== "on"} onClick={() => void take()} />
              <span className="balance" />
            </div>
          </>
        )}
      </footer>
    </main>
  );
}

/** A small copy for looking at, never for sending. */
function small(source: CanvasImageSource, width: number, height: number): ImageData {
  const scale = LOOK / Math.max(width, height);
  const canvas = document.createElement("canvas");
  canvas.width = Math.max(1, Math.round(width * scale)); canvas.height = Math.max(1, Math.round(height * scale));
  const c = canvas.getContext("2d", { willReadFrequently: true })!;
  c.drawImage(source, 0, 0, canvas.width, canvas.height);
  return c.getImageData(0, 0, canvas.width, canvas.height);
}

function frame(v: HTMLVideoElement): ImageData {
  const canvas = document.createElement("canvas");
  const scale = Math.min(1, 1280 / Math.max(v.videoWidth, v.videoHeight));
  canvas.width = Math.round(v.videoWidth * scale); canvas.height = Math.round(v.videoHeight * scale);
  const c = canvas.getContext("2d", { willReadFrequently: true })!;
  c.drawImage(v, 0, 0, canvas.width, canvas.height);
  return c.getImageData(0, 0, canvas.width, canvas.height);
}

/** The camera's own photo where the browser can take one (sharper than the moving picture), else the current picture. */
async function fullPicture(v: HTMLVideoElement, track: MediaStreamTrack): Promise<ImageBitmap> {
  const Capture = (window as unknown as { ImageCapture?: new (t: MediaStreamTrack) => { takePhoto(): Promise<Blob> } }).ImageCapture;
  if (Capture) {
    try {
      const photo = await Promise.race([new Capture(track).takePhoto(), new Promise<never>((_, no) => window.setTimeout(() => no(new Error(t("timeout"))), 4000))]);
      const picture = await createImageBitmap(photo, { imageOrientation: "from-image" });
      if (picture.width >= v.videoWidth || picture.height >= v.videoHeight) return picture;
      picture.close();
    } catch { /* some cameras refuse; the moving picture will do */ }
  }
  return createImageBitmap(v);
}
