//! rppair <udid> <out.plist> [host-name]
//! Over USB (Apple's usbmuxd), asks the iPhone's remotepairingd for a RemotePairing record and writes
//! it to <out.plist>, the way iloader makes pairing files for SideStore. USB pairing is promptless.

use idevice::{
    IdeviceService,
    remote_pairing::{RemotePairingLockdownService, RpPairingFile},
    usbmuxd::{UsbmuxdAddr, UsbmuxdConnection},
};

#[tokio::main(flavor = "current_thread")]
async fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.len() < 3 {
        eprintln!("usage: rppair <udid> <out.plist> [host-name]");
        std::process::exit(2);
    }
    let host = args.get(3).map(String::as_str).unwrap_or("SideLoad");
    match run(&args[1], &args[2], host).await {
        Ok(()) => println!("OK"),
        Err(e) => {
            eprintln!("{e}");
            std::process::exit(1);
        }
    }
}

async fn run(udid: &str, out: &str, host: &str) -> Result<(), Box<dyn std::error::Error>> {
    let mut conn = UsbmuxdConnection::default().await?;
    let device = conn.get_device(udid).await?;
    let addr = UsbmuxdAddr::from_env_var().unwrap_or_default();
    let provider = device.to_provider(addr, "SideLoad");
    let service = RemotePairingLockdownService::connect(&provider).await?;
    let mut client = service.into_client(host)?;
    let mut pairing = RpPairingFile::generate(host);
    client.connect(&mut pairing, async || "000000".to_string()).await?;
    std::fs::write(out, pairing.to_bytes())?;
    Ok(())
}
