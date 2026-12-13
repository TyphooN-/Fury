use fury_wire::package_map::ObjectRef;
use fury_wire::rep_value::{
    NetRole, Physics, RepValue, ceil_log_two, enum_width, read_bool, read_byte, read_double,
    read_enum, read_float, read_fstring, read_int, read_object, read_rotator, read_vector,
    write_fstring,
};
use fury_wire::{BitReader, BitWriter, OutBunch, WireError};

// Ports of the stock C# SelfTests.ValueSerializerSelfTest (ecfe82a6), checks
// 1-12. Cases marked synthetic are additions.

/// Write `value` and read it back: (value read, bits written, bits read).
fn trip<T>(
    value: &RepValue,
    read: impl FnOnce(&mut BitReader<'_>) -> Result<T, WireError>,
) -> (T, usize, usize) {
    let mut bits = BitWriter::new();
    value.write(&mut bits);
    let written = bits.bit_len();
    assert_eq!(written, value.bit_len());
    let bytes = bits.into_bytes();
    let mut reader = BitReader::new(&bytes);
    let back = read(&mut reader).expect("complete value");
    (back, written, reader.pos())
}

#[test]
fn ceil_log_two_matches_the_stock_table() {
    let table = [
        (0, 0),
        (1, 0),
        (2, 1),
        (3, 2),
        (4, 2),
        (5, 3),
        (7, 3),
        (8, 3),
        (9, 4),
        (16, 4),
        (17, 5),
        (255, 8),
        (256, 8),
        (257, 9),
    ];
    for (arg, want) in table {
        assert_eq!(ceil_log_two(arg), want, "ceil_log_two({arg})");
    }
    assert_eq!(ceil_log_two(u32::MAX), 32); // synthetic
}

#[test]
fn bools_and_bytes_are_inline_bits() {
    for value in [true, false] {
        assert_eq!(trip(&RepValue::Bool(value), read_bool), (value, 1, 1));
    }
    for value in [0, 1, 127, 128, 255] {
        assert_eq!(trip(&RepValue::Byte(value), read_byte), (value, 8, 8));
    }
}

#[test]
fn enum_bytes_leave_room_only_for_real_values() {
    // The _MAX entry is never sent, so the width covers num_enums - 1 values.
    for (num_enums, width) in [(1, 0), (2, 0), (3, 1), (4, 2), (5, 2), (256, 8), (257, 8)] {
        assert_eq!(enum_width(num_enums), width);
        for value in 0..num_enums.saturating_sub(1).max(1) {
            let value = u8::try_from(value).expect("byte-backed enum");
            let expect = if width == 0 { 0 } else { u32::from(value) };
            let (back, written, read) = trip(&RepValue::Enum { value, num_enums }, |bits| {
                read_enum(bits, num_enums)
            });
            assert_eq!(
                (back, written, read),
                (expect, width, width),
                "enum {value}/{num_enums}",
            );
        }
    }
    assert_eq!(
        RepValue::net_role(NetRole::Authority, 5),
        RepValue::Enum {
            value: 3,
            num_enums: 5,
        },
    );
    assert_eq!(RepValue::physics(Physics::Walking, 13).bit_len(), 4); // synthetic
}

#[test]
fn ints_floats_and_doubles_keep_their_exact_bits() {
    for value in [0, 1, -1, 42, -12_345, i32::MIN, i32::MAX] {
        assert_eq!(trip(&RepValue::Int(value), read_int), (value, 32, 32));
    }
    // The stock values, with 3.14159 given by its bit pattern and C#'s
    // float.Epsilon as the smallest subnormal.
    for value in [
        0.0,
        1.0,
        -1.5,
        f32::from_bits(0x4049_0fd0),
        f32::MIN,
        f32::MAX,
        f32::from_bits(1),
    ] {
        let (back, written, read) = trip(&RepValue::Float(value), read_float);
        assert_eq!((back.to_bits(), written, read), (value.to_bits(), 32, 32));
    }
    for value in [
        0.0,
        1.0,
        -1.5,
        f64::from_bits(0x4009_21fb_5444_2d11),
        f64::MIN,
        f64::MAX,
        f64::from_bits(1),
    ] {
        let mut bits = BitWriter::new();
        RepValue::Double(value).write(&mut bits);
        assert_eq!(bits.as_bytes(), value.to_le_bytes());
        let (back, written, read) = trip(&RepValue::Double(value), read_double);
        assert_eq!((back.to_bits(), written, read), (value.to_bits(), 64, 64));
    }
}

#[test]
fn fstrings_use_latin1_unless_a_character_needs_utf16() {
    let empty = trip(&RepValue::String(String::new()), read_fstring);
    assert_eq!(empty, (String::new(), 32, 32));
    for text in ["EL1_Mortem", "GOGame.GOCombatGameEL1", "caf\u{e9}"] {
        let bits = 32 + (text.chars().count() + 1) * 8;
        let back = trip(&RepValue::String(text.to_owned()), read_fstring);
        assert_eq!(back, (text.to_owned(), bits, bits));
    }
    let wide = "\u{3a9}-\u{2764}";
    let bits = 32 + (wide.chars().count() + 1) * 16;
    let back = trip(&RepValue::String(wide.to_owned()), read_fstring);
    assert_eq!(back, (wide.to_owned(), bits, bits));

    // Pure ASCII matches the control-channel encoding byte for byte.
    let mut bits = BitWriter::new();
    write_fstring(&mut bits, "HELLO P=1");
    let control = OutBunch::control("HELLO P=1", false, false).expect("ASCII control line");
    assert_eq!(bits.as_bytes(), control.payload());
}

#[test]
fn object_values_use_the_package_map_codec() {
    for reference in [
        ObjectRef::NULL,
        ObjectRef::from_channel(7).expect("in range"),
        ObjectRef::from_net_index(6_686).expect("in range"),
    ] {
        let (back, written, read) = trip(&RepValue::Object(reference), read_object);
        assert_eq!((back, read), (reference, written));
    }
}

#[test]
fn compressed_vectors_truncate_to_whole_units() {
    // (0, 0, 0) is Int(20) of 0 in five bits plus three Int(4) of the bias.
    let origin = RepValue::Vector {
        x: 0.0,
        y: 0.0,
        z: 0.0,
    };
    assert_eq!(trip(&origin, read_vector), ((0.0, 0.0, 0.0), 11, 11));
    for (x, y, z) in [
        (100.9, -50.1, 12.0),
        (1_234.7, -2_000.2, 0.0),
        (-8_000.0, 63.5, 8_191.9),
    ] {
        let (back, _, _) = trip(&RepValue::Vector { x, y, z }, read_vector);
        assert_eq!(back, (x.trunc(), y.trunc(), z.trunc()));
    }
}

#[test]
fn compressed_rotators_keep_only_the_high_byte() {
    let zero = RepValue::Rotator {
        pitch: 0,
        yaw: 0,
        roll: 0,
    };
    assert_eq!(trip(&zero, read_rotator), ((0, 0, 0), 3, 3));
    let two = RepValue::Rotator {
        pitch: 0x1000,
        yaw: 0x2000,
        roll: 0,
    };
    assert_eq!(trip(&two, read_rotator), ((0x1000, 0x2000, 0), 19, 19));
    for (pitch, yaw, roll) in [(0x4000, 0x8000, 0xc000), (0xff00, 0, 0x0100)] {
        let (back, _, _) = trip(&RepValue::Rotator { pitch, yaw, roll }, read_rotator);
        assert_eq!(back, (pitch, yaw, roll));
    }
    // Synthetic: low bytes are dropped and the shift is arithmetic.
    let lossy = RepValue::Rotator {
        pitch: 0x1234,
        yaw: 0x00ff,
        roll: -256,
    };
    assert_eq!(trip(&lossy, read_rotator).0, (0x1200, 0, 0xff00));
}

#[test]
fn flat_structs_and_static_arrays_have_no_framing() {
    let value = RepValue::Struct(vec![
        RepValue::Vector {
            x: 0.0,
            y: 0.0,
            z: 0.0,
        },
        RepValue::Int(-7),
        RepValue::Bool(true),
    ]);
    let back = trip(&value, |bits| {
        Ok((read_vector(bits)?, read_int(bits)?, read_bool(bits)?))
    });
    assert_eq!(back, (((0.0, 0.0, 0.0), -7, true), 44, 44));
    let elements = RepValue::StaticArray(vec![RepValue::Byte(1), RepValue::Byte(2)]);
    assert_eq!(elements.bit_len(), 16); // synthetic
}

#[test]
fn dynamic_arrays_write_nothing() {
    assert_eq!(RepValue::DynArray.bit_len(), 0);
}
