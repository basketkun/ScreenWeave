//! Release selection is independent of a pairing session. Mirrors transport
//! bytes only. The release owner signs the exact UTF-8 payload with ECDSA P-256.
use anyhow::{bail, ensure, Context, Result};
use ring::signature::{UnparsedPublicKey, ECDSA_P256_SHA256_ASN1};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

const KEY: &str = "045e0980b9b641ec0adf7e12df7f53bb103ce5ca5d946018a7b3d56ed87883071b4aa8f0b91057e6758d4d2e5aaa4e4953bef0a90a10d84cfde5fe1a89d6178010";
const FEED: &str =
    "https://raw.githubusercontent.com/basketkun/ScreenWeave/main/updates/preview.json";
const RELEASES: &str = "https://github.com/basketkun/ScreenWeave/releases";
const MIRRORS: [&str; 2] = ["https://gh-proxy.com/", "https://ghproxy.net/"];

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Envelope {
    payload: String,
    signature: String,
}

#[derive(Debug, Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Asset {
    name: String,
    size: u64,
    sha256: String,
    build: u32,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Release {
    tag: String,
    notes: String,
    files: Vec<Asset>,
}

fn urls(url: &str, accelerated: bool) -> Vec<String> {
    if accelerated {
        MIRRORS.iter().map(|s| format!("{s}{url}")).collect()
    } else {
        vec![url.to_owned()]
    }
}

fn check_signed(
    s: &str,
    key: &[u8],
    platform: &str,
    current: u32,
    accelerated: bool,
) -> Result<Value> {
    ensure!(s.len() <= 16_384, "更新信息过长");
    let signed: Envelope = serde_json::from_str(s)?;
    UnparsedPublicKey::new(&ECDSA_P256_SHA256_ASN1, key)
        .verify(signed.payload.as_bytes(), &hex::decode(signed.signature)?)
        .map_err(|_| anyhow::anyhow!("更新签名不匹配"))?;
    let r: Release = serde_json::from_str(&signed.payload)?;
    let tag = &r.tag;
    ensure!(
        tag.len() <= 48
            && tag.starts_with('v')
            && tag.as_bytes().get(1).is_some_and(u8::is_ascii_digit)
            && !tag.contains("..")
            && tag
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || b == b'.' || b == b'-'),
        "版本编号无效"
    );
    ensure!(
        !r.notes.is_empty()
            && r.notes.chars().count() <= 180
            && !r.notes.chars().any(char::is_control),
        "更新说明无效"
    );
    let page = format!("{RELEASES}/tag/{tag}");
    let name = match platform {
        "android" => "ScreenWeave-Android-arm64.apk",
        "tv" => "ScreenWeave-Android-TV.apk",
        "setup" => "ScreenWeave-Setup.exe",
        "portable" => "ScreenWeave-Windows-x64.zip",
        "mac" => "ScreenWeave-Source.zip",
        _ => bail!("不支持的平台"),
    };
    let mut files = r.files.into_iter().filter(|f| f.name == name);
    let a = files.next().context("此版本缺少对应安装包")?;
    ensure!(
        files.next().is_none()
            && a.build > 0
            && (1_000_000..=200_000_000).contains(&a.size)
            && a.sha256.len() == 64
            && a.sha256.bytes().all(|b| b.is_ascii_hexdigit()),
        "安装包信息无效"
    );
    let location = format!("{RELEASES}/download/{tag}/{name}");
    Ok(
        json!({"tag":tag,"notes":r.notes,"available":a.build>current,"file":a,"urls":urls(&location,accelerated),"page":page}),
    )
}

pub(crate) fn check(v: &Value) -> Result<Value> {
    let accelerated = v["accelerated"].as_bool().unwrap_or(false);
    if v.get("feed").is_none() {
        return Ok(json!({"urls":urls(FEED,accelerated)}));
    }
    let current = u32::try_from(v["current"].as_u64().context("缺少本机版本")?)?;
    check_signed(
        v["feed"].as_str().context("缺少更新信息")?,
        &hex::decode(KEY)?,
        v["platform"].as_str().unwrap_or_default(),
        current,
        accelerated,
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use ring::{
        rand::SystemRandom,
        signature::{EcdsaKeyPair, KeyPair, ECDSA_P256_SHA256_ASN1_SIGNING},
    };
    #[test]
    fn signed_feed_chooses_only_the_requested_package() {
        let rng = SystemRandom::new();
        let der = EcdsaKeyPair::generate_pkcs8(&ECDSA_P256_SHA256_ASN1_SIGNING, &rng).unwrap();
        let pair =
            EcdsaKeyPair::from_pkcs8(&ECDSA_P256_SHA256_ASN1_SIGNING, der.as_ref(), &rng).unwrap();
        let sign = |r: &Value| {
            let payload = r.to_string();
            let signature = hex::encode(pair.sign(&rng, payload.as_bytes()).unwrap().as_ref());
            json!({"payload":payload,"signature":signature}).to_string()
        };
        let mut release = json!({"tag":"v0.3.5-preview.10","notes":"电视适配","files":[
            {"name":"ScreenWeave-Android-TV.apk","build":22,"size":16000000,"sha256":"a".repeat(64)},
            {"name":"ScreenWeave-Source.zip","build":25,"size":1300000,"sha256":"e".repeat(64)}
        ]});
        let feed = sign(&release);
        let key = pair.public_key().as_ref();
        let check = |s: &str, p: &str, n, fast| check_signed(s, key, p, n, fast);
        assert_eq!(check(&feed,"tv",21,true).unwrap()["urls"][1],"https://ghproxy.net/https://github.com/basketkun/ScreenWeave/releases/download/v0.3.5-preview.10/ScreenWeave-Android-TV.apk");
        assert_eq!(
            check(&feed, "tv", 20, false).unwrap()["urls"]
                .as_array()
                .unwrap()
                .len(),
            1
        );
        for n in [22, 23] {
            assert_eq!(check(&feed, "tv", n, true).unwrap()["available"], false);
        }
        assert!(check(&feed, "android", 21, true).is_err());
        assert!(check(&feed, "setup", 0, true).is_err());
        assert!(check(&feed.replace("16000000", "16000001"), "tv", 21, true).is_err());
        assert!(check_signed(&feed, &hex::decode(KEY).unwrap(), "tv", 21, true).is_err());
        assert!(check("<html>", "tv", 21, true).is_err());
        assert!(check(&"a".repeat(16385), "tv", 21, true).is_err());
        assert_eq!(check(&feed, "mac", 24, false).unwrap()["available"], true);
        release["tag"] = json!("v1/../../main");
        assert!(check(&sign(&release), "tv", 21, false).is_err());
        release["tag"] = json!("v1");
        let same = release["files"][0].clone();
        release["files"].as_array_mut().unwrap().push(same);
        assert!(check(&sign(&release), "tv", 21, false).is_err());
    }
    #[test]
    fn published_index_verifies_for_every_channel() {
        // A packaged source archive cannot include its own digest.
        let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../updates/preview.json");
        if !path.exists() {
            return;
        }
        let feed = std::fs::read_to_string(path).unwrap();
        for platform in ["android", "tv", "setup", "portable", "mac"] {
            let v = json!({"feed":feed, "current":0, "platform":platform});
            let latest = check(&v).unwrap();
            assert_eq!(latest["available"], true);
            let mut current = v.clone();
            current["current"] = latest["file"]["build"].clone();
            assert_eq!(check(&current).unwrap()["available"], false);
        }
    }

    #[test]
    fn direct_is_private_from_mirrors() {
        let endpoints = check(&json!({})).unwrap();
        assert_eq!(endpoints["urls"], json!([FEED]));
        assert_eq!(urls(FEED, true).len(), 2);
    }
}
