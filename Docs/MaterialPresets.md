# Material presets

Every preset is a `MaterialPresetData` with a Young's modulus E (Pa) and a Poisson ratio. Nothing in the solver
knows about organs: a liver behaves like a liver only because its preset has the modulus of liver tissue.

## How the numbers reach the solver

`SoftBodyState.ApplyMaterialCompliance` turns E and the Poisson ratio into an XPBD compliance for every constraint,
from that constraint's own rest length or rest volume, so a preset gives the same response at any mesh resolution
and object size:

| Constraint | Stiffness used |
| --- | --- |
| Lattice edge, surface to interior link, surface edge of a volume body | k = E L |
| Surface edge of a surface (shell) body, thickness t | k = 0.866 E t |
| Shear diagonal | k = G L, with G = E / (2 (1 + nu)) |
| Distance and dihedral bending | hinge stiffness 3 D, with D = E t^3 / (12 (1 - nu^2)) times the BendingStiffness scale |
| Tetrahedron (C = 6 dV) | compliance 36 V0 / K, with K = E / (3 (1 - 2 nu)) |
| Closed surface pressure (C = dV) | compliance V0 / K |
| Shape matching cluster (volume bodies) | each member is a spring to its goal with k = 24 G L / N (cluster size L, N members) |

In a volume body the shape matching clusters come on top of the links, so a volume body is stiffer than its links
alone (roughly up to twice in shear). The clusters exist because they reach across several particles in one solver
pass: at Quest substep counts a chain of links alone lets a stiff body sag under its own weight. Splitting the
stiffness between links and clusters (softening the links by the cluster share) was tried; it made the softest
preset (Brain) pop and tear at rest in drop tests, so it is not used.

`MaterialPresetData.Compliance` multiplies every compliance (1 = as preset, larger = softer). Setting
`ShapeMatchingStiffness` to a value from 0 to 1 replaces the physical cluster stiffness by a fixed fraction per
substep (tuning only); 0 disables the clusters.

## Preset values

| Preset | E | Poisson ratio | Density (kg/m^3) | Source of E |
| --- | --- | --- | --- | --- |
| Liver | 4.8 kPa | 0.48 | 1050 | Transient elastography, median of 105 healthy children 4.8 kPa (range 2.4 to 6.5) (Chen et al., 2016) . Adult MR elastography gives a shear modulus of 2.14 +/- 0.28 kPa in 102 healthy volunteers (Obrzut et al., 2019), that is E about 6.4 kPa |
| Kidney | 14.7 kPa | 0.48 | 1050 | MR elastography of the renal parenchyma in 10 healthy adults: shear modulus 4.9 +/- 0.5 kPa at 45 Hz (9.4 kPa at 76 Hz) (Rouviere et al., 2011); E = 3 G. Density as Liver (not measured here) |
| Brain | 1.6 kPa | 0.48 | 1040 | Flat punch indentation: grey matter 1.389 kPa, white matter 1.895 kPa (Budday et al., 2015) |
| Fat | 3.25 kPa | 0.47 | 920 | Breast fat and fibroglandular tissue at small strain, 3.25 kPa (Samani et al., 2007) |
| Muscle | 25 kPa | 0.47 | 1060 | MR elastography of relaxed calf muscle: shear modulus 3.7 kPa across the fibres; 16.77 kPa along the fibres as cited there (Kang et al., 2007). E is about 3 G for nearly incompressible tissue, so 11 to 50 kPa |
| Skin | 0.5 MPa | 0.45 | 1100 | 0.42 to 0.85 MPa by torsion. Other methods give 4.6 to 20 MPa (tension), 0.05 to 0.15 MPa (suction) and 1.1 to 8 kPa (indentation), as reviewed by Isaza et al. (2019) |
| Cartilage | 0.6 MPa | 0.45 | 1100 | Articular cartilage 0.45 to 0.80 MPa (Wikipedia, "Cartilage") |
| Tendon | 1 GPa | 0.45 | 1100 | 0.5 to 1.5 GPa (WikiMSK, tendon biomechanics) |
| Rubber | 10 MPa | 0.49 | 1100 | Rubber at small strain 0.01 to 0.1 GPa (Wikipedia, "Young's modulus") |
| GenericSoft | 10 kPa | 0.45 | 1000 | Engineering default, not measured |
| Foam | 50 kPa | 0.30 | 80 | Engineering default, not measured |
| Cloth | 10 MPa | 0.30 | 300 | Engineering default, not measured |
| Rope | 1 GPa | 0.30 | 900 | Engineering default, not measured |

Densities, friction, tear thresholds, cut resistance, thickness, air damping and `DeformationDamping` are typical
engineering values chosen for stable, plausible behaviour. They are not taken from measurements.

## Limits you should know

* Real tissue is nonlinear (it stiffens with strain), viscoelastic, anisotropic and differs between people and
  between measurement methods (the skin row shows a spread of four orders of magnitude). The presets are single
  small strain moduli, so they are a starting point, not a validated tissue model.
* The simulated stiffness has not been compared with finite element results or experiments. What is measured is
  that the presets now differ in the expected order: a 10 cm ball resting on a floor for 2 s at QuestBalanced keeps
  about 87 percent of its height with Brain, 91 percent with Liver and 94 percent with Tendon
  (`PhysicsBehaviourTests.SofterPresetSagsMoreUnderItsOwnWeight`).
* With few substeps a stiff material still gives: most of the 6 percent height loss of the Tendon ball is solver and
  contact error (a flattened contact patch), not material. More substeps reduce it (QuestHigh, Desktop).
* `RecoveryRate` is reserved. There is no plasticity model yet, so it has no effect.

## References

Budday, S., Nay, R., de Rooij, R., Steinmann, P., Wyrobek, T., Ovaert, T. C., & Kuhl, E. (2015). Mechanical
properties of gray and white matter brain tissue by indentation. Journal of the Mechanical Behavior of Biomedical
Materials, 46, 318-330. https://doi.org/10.1016/j.jmbbm.2015.02.024

Chen, B., Schreiber, R. A., Human, D. G., et al. (2016). Assessment of liver stiffness in
pediatric Fontan patients using transient elastography. Canadian Journal of Gastroenterology and Hepatology, 2016,
1-7. https://doi.org/10.1155/2016/7125193

Isaza, J. A., Lacroix, D., & Ramírez Patiño, J. F. (2019). Influence of indentation test factors on the mechanical
response of the skin. Universitas Scientiarum, 24(1), 49-72. https://doi.org/10.11144/javeriana.sc24-1.ioit

Kang, Y., Oida, T., Jung, D. Y., et al. (2007). Non-invasive measurement of in-vivo elasticity of skeletal muscles
with MR-elastography. Key Engineering Materials, 342-343, 901-904.
https://doi.org/10.4028/www.scientific.net/kem.342-343.901

Obrzut, M., Atamaniuk, V., Obrzut, B., et al. (2019). Normative values for magnetic resonance elastography-based
liver stiffness in a healthy population. Polish Archives of Internal Medicine. https://doi.org/10.20452/pamw.4456

Rouvière, O., Souchon, R., Pagnoux, G., et al. (2011). Magnetic resonance elastography of the kidneys: feasibility and
reproducibility in young healthy adults. Journal of Magnetic Resonance Imaging, 34(4), 880-886.
https://doi.org/10.1002/jmri.22670

Samani, A., Zubovits, J., & Plewes, D. B. (2007). Elastic moduli of normal and pathological human breast tissues: an
inversion-technique-based investigation of 169 samples. Physics in Medicine and Biology, 52(6), 1565-1576.
https://doi.org/10.1088/0031-9155/52/6/002

The author lists of Chen et al. (2016), Kang et al. (2007), Obrzut et al. (2019) and Rouvière et al. (2011) show the first three authors only; the full lists
were not checked.
