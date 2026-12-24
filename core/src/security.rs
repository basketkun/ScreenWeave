//! Mutual proof of key ownership via rustls TLS 1.3. Devices are their
//! certificate fingerprints, not names, IPs or CA-issued DNS identities.
//! A new connection is quarantined until BOTH users compare the channel
//! binding. All established peers are matched by the complete SHA-256 pin.
use anyhow::{ensure, Context, Result};
use base64::{engine::general_purpose::STANDARD, Engine as _};
use quinn::{
    crypto::rustls::{QuicClientConfig, QuicServerConfig},
    Connection, Endpoint, TransportConfig,
};
use rustls::{
    client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier},
    pki_types::{CertificateDer, PrivatePkcs8KeyDer, ServerName, UnixTime},
    server::danger::{ClientCertVerified, ClientCertVerifier},
    DigitallySignedStruct, DistinguishedName, SignatureScheme,
};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{sync::Arc, time::Duration};

pub const PORT: u16 = 48371;
const ALPN: &[u8] = b"screenweave/1";
#[derive(Serialize, Deserialize)]
pub struct Identity {
    cert: String,
    key: String,
}
impl Identity {
    pub fn new() -> Result<Self> {
        let p = rcgen::generate_simple_self_signed(vec!["screenweave.local".into()])?;
        Ok(Self {
            cert: STANDARD.encode(p.cert.der()),
            key: STANDARD.encode(p.key_pair.serialize_der()),
        })
    }
    pub fn encode(&self) -> String {
        STANDARD.encode(serde_json::to_vec(self).unwrap())
    }
    pub fn decode(s: &str) -> Result<Self> {
        Ok(serde_json::from_slice(&STANDARD.decode(s)?)?)
    }
    pub fn id(&self) -> Result<String> {
        Ok(fingerprint(&STANDARD.decode(&self.cert)?))
    }
    pub fn bind(&self, addr: std::net::SocketAddr) -> Result<Endpoint> {
        // Quinn is compiled with its cross-platform rustls-ring feature.
        #[allow(deprecated)]
        let provider = Arc::new(rustls::crypto::ring::default_provider());
        let verifier = Arc::new(PeerProof(provider.clone()));
        let key = PrivatePkcs8KeyDer::from(STANDARD.decode(&self.key)?);
        let chain = vec![CertificateDer::from(STANDARD.decode(&self.cert)?)];
        let versions = &[&rustls::version::TLS13];
        let mut server = rustls::ServerConfig::builder_with_provider(provider.clone())
            .with_protocol_versions(versions)?
            .with_client_cert_verifier(verifier.clone())
            .with_single_cert(chain.clone(), key.clone_key().into())?;
        server.alpn_protocols = vec![ALPN.to_vec()];
        server.send_tls13_tickets = 0;
        let mut client = rustls::ClientConfig::builder_with_provider(provider)
            .with_protocol_versions(versions)?
            .dangerous()
            .with_custom_certificate_verifier(verifier)
            .with_client_auth_cert(chain, key.into())?;
        client.alpn_protocols = vec![ALPN.to_vec()];
        client.resumption = rustls::client::Resumption::disabled();
        let mut transport = TransportConfig::default();
        transport
            .max_idle_timeout(Some(Duration::from_secs(8).try_into()?))
            .max_concurrent_bidi_streams(1_u32.into())
            .max_concurrent_uni_streams(4_u32.into())
            .datagram_receive_buffer_size(Some(65536))
            .datagram_send_buffer_size(8192);
        // Limit per-stream backlog on desktops. Priority cannot preempt
        // file bytes already queued ahead of input in the network stack.
        // Keep connection-level credit available for the control stream.
        #[cfg(not(target_os = "android"))]
        transport.stream_receive_window((128 * 1024_u32).into());
        let transport = Arc::new(transport);
        let mut sc =
            quinn::ServerConfig::with_crypto(Arc::new(QuicServerConfig::try_from(server)?));
        sc.transport_config(transport.clone());
        sc.migration(false);
        let mut cc = quinn::ClientConfig::new(Arc::new(QuicClientConfig::try_from(client)?));
        cc.transport_config(transport);
        let mut ep =
            Endpoint::server(sc, addr).context("无法绑定局域网端口，可能已启动另一个实例")?;
        ep.set_default_client_config(cc);
        Ok(ep)
    }
}
fn fingerprint(data: &[u8]) -> String {
    hex::encode(Sha256::digest(data))
}
pub fn remote(c: &Connection) -> Result<(String, String)> {
    let certs = c
        .peer_identity()
        .and_then(|x| x.downcast::<Vec<CertificateDer<'static>>>().ok())
        .context("缺少设备证书")?;
    ensure!(certs.len() == 1, "设备证书链无效");
    let id = fingerprint(certs[0].as_ref());
    let mut out = [0u8; 8];
    c.export_keying_material(&mut out, b"EXPORTER-ScreenWeave-pairing-v1", b"")
        .map_err(|_| anyhow::anyhow!("无法生成配对校验码"))?;
    let code = format!("{:08}", u64::from_be_bytes(out) % 100_000_000);
    Ok((id, code))
}
#[derive(Debug)]
struct PeerProof(Arc<rustls::crypto::CryptoProvider>);
impl PeerProof {
    fn leaf(
        &self,
        cert: &CertificateDer<'_>,
        extra: &[CertificateDer<'_>],
    ) -> std::result::Result<(), rustls::Error> {
        if !extra.is_empty() || cert.len() > 4096 || cert.is_empty() {
            return Err(rustls::Error::General("Invalid device certificate".into()));
        }
        Ok(())
    }
}
macro_rules! proof {
    () => {
        fn verify_tls12_signature(
            &self,
            _: &[u8],
            _: &CertificateDer<'_>,
            _: &DigitallySignedStruct,
        ) -> Result<HandshakeSignatureValid, rustls::Error> {
            Err(rustls::Error::General("TLS 1.3 required".into()))
        }
        fn verify_tls13_signature(
            &self,
            msg: &[u8],
            cert: &CertificateDer<'_>,
            sig: &DigitallySignedStruct,
        ) -> Result<HandshakeSignatureValid, rustls::Error> {
            rustls::crypto::verify_tls13_signature(
                msg,
                cert,
                sig,
                &self.0.signature_verification_algorithms,
            )
        }
        fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
            self.0.signature_verification_algorithms.supported_schemes()
        }
    };
}
impl ServerCertVerifier for PeerProof {
    fn verify_server_cert(
        &self,
        cert: &CertificateDer<'_>,
        extra: &[CertificateDer<'_>],
        _: &ServerName<'_>,
        _: &[u8],
        _: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        self.leaf(cert, extra)?;
        Ok(ServerCertVerified::assertion())
    }
    proof!();
}
impl ClientCertVerifier for PeerProof {
    fn root_hint_subjects(&self) -> &[DistinguishedName] {
        &[]
    }
    fn verify_client_cert(
        &self,
        cert: &CertificateDer<'_>,
        extra: &[CertificateDer<'_>],
        _: UnixTime,
    ) -> Result<ClientCertVerified, rustls::Error> {
        self.leaf(cert, extra)?;
        Ok(ClientCertVerified::assertion())
    }
    proof!();
}
pub fn local_addr(addr: std::net::SocketAddr) -> bool {
    match addr.ip() {
        std::net::IpAddr::V4(v) => {
            (v.is_private() || v.is_loopback() || v.is_link_local())
                && !v.is_broadcast()
                && !v.is_multicast()
                && !v.is_unspecified()
                && addr.port() != 0
        }
        _ => false,
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn round_trip_identity() {
        let i = Identity::new().unwrap();
        assert_eq!(
            i.id().unwrap(),
            Identity::decode(&i.encode()).unwrap().id().unwrap()
        );
        assert_ne!(i.id().unwrap(), Identity::new().unwrap().id().unwrap())
    }
    #[test]
    fn local_only() {
        assert!(local_addr("192.168.2.22:3949".parse().unwrap()));
        assert!(!local_addr("8.8.8.8:443".parse().unwrap()))
    }
}
