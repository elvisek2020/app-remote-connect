//! Nejjednodušší obraz H.264 pro zkoušky, aby nebyl potřeba kodér: samé klíčové snímky, v nichž každý blok 16 × 16 bodů
//! nese své barvy bez komprese (I_PCM). Dekodér je proto musí vrátit přesně.
//! Používá ho i zkušební server v testing/rdp/server.

/// Hodnoty jednoho bloku: jas horních a dolních osmi řádků, U a V.
pub type Block = [u8; 4];

#[derive(Default)]
struct Bits {
    bytes: Vec<u8>,
    /// Kolik bitů posledního bajtu je obsazených; 0 znamená, že začne nový.
    used: u32,
}

impl Bits {
    fn put(&mut self, value: u32, count: u32) {
        for index in (0..count).rev() {
            if self.used == 0 {
                self.bytes.push(0);
            }
            let bit = u8::from(value >> index & 1 == 1);
            *self.bytes.last_mut().expect("bajt je přidaný výš") |= bit << (7 - self.used);
            self.used = (self.used + 1) % 8;
        }
    }

    /// Číslo bez znaménka v Exp-Golombově kódu (H.264, 9.1).
    fn number(&mut self, value: u32) {
        let length = 32 - (value + 1).leading_zeros();
        self.put(0, length - 1);
        self.put(value + 1, length);
    }

    /// Zakončí jednotku NAL: koncový bit a pojistka proti náhodnému začátku jednotky uvnitř dat.
    fn unit(mut self, header: u8) -> Vec<u8> {
        self.put(1, 1);
        let mut unit = vec![0, 0, 0, 1, header];
        let mut zeros = 0;
        for byte in self.bytes {
            if zeros == 2 && byte <= 3 {
                unit.push(3);
                zeros = 0;
            }
            zeros = if byte == 0 { zeros + 1 } else { 0 };
            unit.push(byte);
        }
        unit
    }
}

/// `full_range` je údaj o rozsahu v hlavičce, `None` ho vynechá. `index` rozlišuje sousední snímky.
pub fn key_frame(columns: u32, rows: u32, full_range: Option<bool>, index: u32, block: impl Fn(u32, u32) -> Block) -> Vec<u8> {
    let mut sps = Bits::default();
    // Profil Baseline, úroveň 5.1.
    sps.put(0x42_C0_33, 24);
    for value in [0, 0, 2, 1] {
        sps.number(value); // číslo sady, délka frame_num, pořadí snímků podle dat, jeden referenční snímek
    }
    sps.put(0, 1);
    sps.number(columns - 1);
    sps.number(rows - 1);
    sps.put(0b110, 3); // celé snímky, přímá predikce 8 × 8, bez ořezu
    sps.put(u32::from(full_range.is_some()), 1);
    if let Some(full_range) = full_range {
        // Z nepovinných údajů jen druh signálu: neurčený formát, rozsah, bez popisu barev.
        sps.put(0b001, 3);
        sps.put(5, 3);
        sps.put(u32::from(full_range), 1);
        sps.put(0, 7);
    }

    let mut pps = Bits::default();
    pps.put(0b1100_1110_0011_1000, 16);

    let mut slice = Bits::default();
    for value in [0, 7, 0] {
        slice.number(value); // první blok, samé bloky I, číslo sady
    }
    slice.put(0, 4);
    slice.number(index % 2);
    slice.put(0, 2);
    slice.number(0);
    for (row, column) in (0..rows).flat_map(|row| (0..columns).map(move |column| (row, column))) {
        let [upper, lower, u, v] = block(column, row);
        slice.number(25); // I_PCM
        slice.used = 0; // zarovnání na celý bajt
        slice.bytes.extend([upper; 128]);
        slice.bytes.extend([lower; 128]);
        slice.bytes.extend([u; 64]);
        slice.bytes.extend([v; 64]);
    }
    [sps.unit(0x67), pps.unit(0x68), slice.unit(0x65)].concat()
}
