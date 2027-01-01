use lzma_rust2::XzReader;
use sha2::{Digest, Sha256};
use std::io::{self, Read};

const RUNTIME_SIZE: u64 = 91_081_032;
const RUNTIME_SHA256: &str = "48d1892809ac34d21aed7b21b3fbf6d6a4273b34a6637215e02f2d8fcefcb38e";
const PACKED_SHA256: &str = "7f332f3e742bc990d98493478b747fcda90580c24e50c5aa3df9b185892eead4";

pub(crate) fn decode() -> io::Result<()> {
    let invalid = |message| io::Error::new(io::ErrorKind::InvalidData, message);
    let mut packed = Vec::new();
    io::stdin().lock().take(40 * 1024 * 1024 + 1).read_to_end(&mut packed)?;
    if packed.len() > 40 * 1024 * 1024
        || format!("{:x}", Sha256::digest(&packed)) != PACKED_SHA256
    {
        return Err(invalid("Unexpected Codex Pets runtime archive"));
    }
    let mut decoded = Vec::with_capacity(RUNTIME_SIZE as usize);
    XzReader::new(&packed[..], false)
        .take(RUNTIME_SIZE + 1)
        .read_to_end(&mut decoded)?;
    if decoded.len() as u64 != RUNTIME_SIZE
        || format!("{:x}", Sha256::digest(&decoded)) != RUNTIME_SHA256
    {
        return Err(invalid("Unexpected Codex Pets runtime"));
    }
    io::Write::write_all(&mut io::stdout().lock(), &decoded)
}
