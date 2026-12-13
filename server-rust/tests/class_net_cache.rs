use std::sync::Arc;

use fury_wire::class_net_cache::{CacheError, ClassNetCache, NetFieldEntry, NetFieldKind};

// Ports of the stock C# SelfTests.ClassNetCacheSelfTest (ecfe82a6): a
// synthetic three-class chain, no packages needed.

fn property(handle: u32, name: &str, owner: &str) -> NetFieldEntry {
    NetFieldEntry {
        handle,
        name: name.to_owned(),
        owner_class: owner.to_owned(),
        kind: NetFieldKind::Property,
        type_name: "UIntProperty".to_owned(),
        array_dim: 1,
        reliable: true,
        is_dynamic_array: false,
    }
}

fn leaf() -> ClassNetCache {
    let root = ClassNetCache::new(
        "Root",
        None,
        vec![property(0, "a", "Root"), property(1, "b", "Root")],
    )
    .expect("root handles 0..2");
    let mid = ClassNetCache::new(
        "Mid",
        Some(Arc::new(root)),
        vec![
            property(2, "c", "Mid"),
            property(3, "d", "Mid"),
            property(4, "e", "Mid"),
        ],
    )
    .expect("mid handles 2..5");
    ClassNetCache::new("Leaf", Some(Arc::new(mid)), vec![property(5, "f", "Leaf")])
        .expect("leaf handle 5")
}

fn name_at(cache: &ClassNetCache, handle: u32) -> Option<&str> {
    cache
        .get_from_index(handle)
        .map(|field| field.name.as_str())
}

#[test]
fn fields_base_accumulates_root_first() {
    let leaf = leaf();
    let chain = leaf.chain();
    let bases: Vec<_> = chain
        .iter()
        .map(|cache| (cache.class_name(), cache.fields_base(), cache.max_index()))
        .collect();
    assert_eq!(bases, [("Root", 0, 2), ("Mid", 2, 5), ("Leaf", 5, 6)]);
    assert_eq!(leaf.parent().map(ClassNetCache::class_name), Some("Mid"));
    assert_eq!(leaf.fields().len(), 1);
}

#[test]
fn get_from_index_walks_to_the_owning_class() {
    // The stock check for handle -1 has no counterpart: handles are unsigned.
    let leaf = leaf();
    assert_eq!(name_at(&leaf, 0), Some("a"));
    assert_eq!(name_at(&leaf, 3), Some("d"));
    assert_eq!(name_at(&leaf, 5), Some("f"));
    assert_eq!(name_at(&leaf, 6), None);
    assert_eq!(name_at(&leaf, u32::MAX), None);
}

#[test]
fn all_fields_runs_in_handle_order() {
    let leaf = leaf();
    let all: Vec<_> = leaf
        .all_fields()
        .map(|field| {
            (
                field.handle,
                field.name.as_str(),
                field.owner_class.as_str(),
            )
        })
        .collect();
    assert_eq!(
        all,
        [
            (0, "a", "Root"),
            (1, "b", "Root"),
            (2, "c", "Mid"),
            (3, "d", "Mid"),
            (4, "e", "Mid"),
            (5, "f", "Leaf"),
        ],
    );
}

#[test]
fn handles_must_continue_the_parent_range() {
    // Synthetic: the C# reference documents this invariant; the port enforces it.
    let root =
        Arc::new(ClassNetCache::new("Root", None, vec![property(0, "a", "Root")]).expect("root"));
    let gap = ClassNetCache::new("Gap", Some(root), vec![property(2, "x", "Gap")]);
    assert_eq!(
        gap.err(),
        Some(CacheError::HandleMismatch {
            position: 0,
            expected: 1,
            found: 2,
        }),
    );
    let empty = ClassNetCache::new("Empty", None, Vec::new()).expect("empty class");
    assert_eq!(
        (empty.fields_base(), empty.max_index(), name_at(&empty, 0)),
        (0, 0, None),
    );
    assert_eq!(empty.all_fields().count(), 0);
}
