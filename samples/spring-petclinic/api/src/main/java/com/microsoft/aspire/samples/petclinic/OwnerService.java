package com.microsoft.aspire.samples.petclinic;

import static com.microsoft.aspire.samples.petclinic.ClinicTelemetry.OWNER_CITY;
import static com.microsoft.aspire.samples.petclinic.ClinicTelemetry.OWNER_ID;
import static com.microsoft.aspire.samples.petclinic.ClinicTelemetry.PET_ID;
import static com.microsoft.aspire.samples.petclinic.ClinicTelemetry.PET_NAME;
import static com.microsoft.aspire.samples.petclinic.ClinicTelemetry.PET_SPECIES;

import io.opentelemetry.api.common.Attributes;
import io.opentelemetry.api.trace.Span;

import org.slf4j.Logger;
import org.slf4j.LoggerFactory;
import org.springframework.dao.DataIntegrityViolationException;
import org.springframework.stereotype.Service;
import org.springframework.transaction.annotation.Transactional;

import com.microsoft.aspire.samples.petclinic.ApiModels.CreateOwnerRequest;
import com.microsoft.aspire.samples.petclinic.ApiModels.CreatePetRequest;

/** Registers owners and their pets at the front desk. */
@Service
public class OwnerService {
    private static final Logger log = LoggerFactory.getLogger(OwnerService.class);

    private final OwnerRepository owners;
    private final PetRepository pets;
    private final ClinicTelemetry telemetry;

    public OwnerService(OwnerRepository owners, PetRepository pets, ClinicTelemetry telemetry) {
        this.owners = owners;
        this.pets = pets;
        this.telemetry = telemetry;
    }

    /**
     * Registers an owner, and their first pet if the request includes one. {@code owners.save} inserts both in one
     * transaction. This method isn't {@code @Transactional}, so when a concurrent registration of the same owner wins
     * the race, the failed insert has rolled back before the winner is looked up.
     */
    public Owner register(CreateOwnerRequest request) {
        return telemetry.inSpan("register owner", span -> {
            var owner = new Owner(request.firstName().strip(), request.lastName().strip(), request.address().strip(),
                request.city().strip(), request.telephone());
            span.setAttribute(OWNER_CITY, owner.getCity());
            var pet = request.pet() == null ? null : newPet(request.pet());
            if (pet != null) {
                owner.addPet(pet);
                span.setAttribute(PET_SPECIES, pet.getType());
            }

            var existing = owners.findByRegistrationKey(owner.getRegistrationKey());
            if (existing.isPresent()) {
                throw duplicateOwner(span, existing.get());
            }
            try {
                owners.save(owner);
            } catch (DataIntegrityViolationException e) {
                // Another request registered the same owner after the check above, so the unique registration key
                // rejected this insert.
                throw duplicateOwner(span, owners.findByRegistrationKey(owner.getRegistrationKey()).orElseThrow(() -> e));
            }

            span.setAttribute(OWNER_ID, owner.getId());
            span.addEvent("owner.registered", Attributes.of(OWNER_ID, owner.getId()));
            telemetry.ownerRegistered();
            log.atInfo()
                .addKeyValue("petclinic.owner.id", owner.getId())
                .addKeyValue("petclinic.owner.city", owner.getCity())
                .log("Registered owner {} {} from {}", owner.getFirstName(), owner.getLastName(), owner.getCity());
            if (pet != null) {
                petRegistered(span, owner, pet);
            }
            return owner;
        });
    }

    @Transactional
    public Pet addPet(long ownerId, CreatePetRequest request) {
        return telemetry.inSpan("add pet", span -> {
            span.setAttribute(OWNER_ID, ownerId);
            span.setAttribute(PET_SPECIES, request.type());
            // Locking the owner's row serializes pet registrations for the owner, so two requests can't both pass the
            // duplicate-name check below.
            var owner = owners.findLockedById(ownerId).orElseThrow(() -> ClinicProblem.ownerNotFound(ownerId));
            var pet = newPet(request);
            if (pets.existsByOwnerIdAndNameIgnoreCase(ownerId, pet.getName())) {
                throw ClinicProblem.duplicatePet(owner, pet.getName());
            }

            owner.addPet(pet);
            pets.save(pet);
            petRegistered(span, owner, pet);
            return pet;
        });
    }

    private static Pet newPet(CreatePetRequest request) {
        return new Pet(request.name().strip(), request.type(), request.birthDate());
    }

    private static void petRegistered(Span span, Owner owner, Pet pet) {
        span.setAttribute(PET_ID, pet.getId());
        span.addEvent("pet.registered", Attributes.of(PET_ID, pet.getId(), PET_NAME, pet.getName()));
        log.atInfo()
            .addKeyValue("petclinic.owner.id", owner.getId())
            .addKeyValue("petclinic.pet.id", pet.getId())
            .addKeyValue("petclinic.pet.species", pet.getType())
            .log("Registered {} the {} for {} {}", pet.getName(), pet.getType(), owner.getFirstName(), owner.getLastName());
    }

    private static ClinicProblem duplicateOwner(Span span, Owner existing) {
        span.setAttribute(OWNER_ID, existing.getId());
        log.atWarn()
            .addKeyValue("petclinic.owner.id", existing.getId())
            .log("{} {} is already registered as owner {}", existing.getFirstName(), existing.getLastName(), existing.getId());
        return ClinicProblem.duplicateOwner(existing);
    }
}